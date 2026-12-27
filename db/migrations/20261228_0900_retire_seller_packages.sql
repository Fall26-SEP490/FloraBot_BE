-- Keep annual kiosk leases and their payments; remove the seller-wide package catalog.
-- Apply after all 20261227 migrations. Historical migration files remain immutable.
BEGIN;
SET LOCAL lock_timeout = '5s';

-- Existing applications already snapshot the annual fee and slot layout.
UPDATE kiosk_ops.kiosk_applications a
SET annual_fee = p.annual_fee
FROM identity.subscription_packages p
WHERE a.package_id = p.id AND a.annual_fee IS NULL;

ALTER TABLE identity.sellers RENAME COLUMN package_expires_at TO lease_expires_at;
ALTER TABLE identity.sellers RENAME COLUMN package_expires_at_ts TO lease_expires_at_ts;
-- Legacy rule required an expiry date for ACTIVE/PAST_DUE sellers. With
-- per-kiosk leases, a seller can be PAST_DUE without any remaining lease row.
ALTER TABLE identity.sellers DROP CONSTRAINT IF EXISTS sellers_check1;

-- Adapt the installed functions, preserving later fixes in their definitions.
DO $migration$
DECLARE
  definition text;
  package_insert_start integer;
  package_insert_end integer;
  package_insert_tail constant text := 'RETURNING id INTO v_package;';
BEGIN
  definition := pg_get_functiondef('flow.request_kiosk_inventory_application(uuid,uuid,text,text,text,text,text,text,uuid)'::regprocedure);
  IF strpos(definition, 'INSERT INTO identity.subscription_packages') = 0
     OR strpos(definition, 'v_package uuid') = 0 THEN
    RAISE EXCEPTION 'Unexpected kiosk application function; inspect installed migrations';
  END IF;
  definition := replace(definition, 'v_package uuid;', '');
  package_insert_start := strpos(definition, 'INSERT INTO identity.subscription_packages(');
  package_insert_end := strpos(definition, package_insert_tail);
  IF package_insert_start = 0 OR package_insert_end < package_insert_start THEN
    RAISE EXCEPTION 'Could not locate package insert in kiosk application function';
  END IF;
  definition := left(definition, package_insert_start - 1)
    || substr(definition, package_insert_end + length(package_insert_tail));
  definition := replace(definition, 'kiosk_applications(id,customer_id,seller_id,package_id,shop_name',
    'kiosk_applications(id,customer_id,seller_id,shop_name');
  definition := replace(definition, 'VALUES(result,p_actor,p_seller,v_package,btrim(p_shop)',
    'VALUES(result,p_actor,p_seller,btrim(p_shop)');
  definition := replace(definition, 'package_name,annual_fee', 'annual_fee');
  definition := replace(definition, '''AWAITING_PAYMENT'',''Kiosk ''||k.code,v_fee',
    '''AWAITING_PAYMENT'',v_fee');
  IF strpos(definition, 'v_package') > 0 OR strpos(definition, 'identity.subscription_packages') > 0
     OR strpos(definition, 'seller_id,package_id') > 0 OR strpos(definition, 'package_name') > 0 THEN
    RAISE EXCEPTION 'Could not remove package creation from kiosk application function';
  END IF;
  EXECUTE definition;

  definition := pg_get_functiondef('flow.kiosk_application_handover(uuid,uuid,timestamptz)'::regprocedure);
  IF strpos(definition, 'app.package_id') = 0 THEN
    RAISE EXCEPTION 'Unexpected kiosk handover function; inspect installed migrations';
  END IF;
  definition := replace(definition, 'status, package_id, package_expires_at',
    'status, package_expires_at');
  definition := replace(definition, '''ACTIVE'', app.package_id,', '''ACTIVE'',');
  definition := replace(definition, 'seller_id, kiosk_id, package_id, period_from',
    'seller_id, kiosk_id, period_from');
  definition := replace(definition, 'v_seller_id, k.id, app.package_id,',
    'v_seller_id, k.id,');
  definition := replace(definition, 'package_expires_at', 'lease_expires_at');
  definition := replace(definition, '''package'', app.package_name,',
    '''annual_fee'', app.annual_fee,');
  IF strpos(definition, 'app.package_id') > 0 OR strpos(definition, 'seller_id, kiosk_id, package_id') > 0
     OR strpos(definition, 'status, package_id') > 0 OR strpos(definition, 'app.package_name') > 0 THEN
    RAISE EXCEPTION 'Could not remove package from kiosk handover function';
  END IF;
  EXECUTE definition;

  definition := pg_get_functiondef('flow.request_kiosk_renewal(uuid,uuid)'::regprocedure);
  IF strpos(definition, 'v_latest.package_id') = 0 THEN
    RAISE EXCEPTION 'Unexpected kiosk renewal function; inspect installed migrations';
  END IF;
  definition := replace(definition, 'seller_id,kiosk_id,package_id,period_from',
    'seller_id,kiosk_id,period_from');
  definition := replace(definition, 'v_seller,p_kiosk,v_latest.package_id,v_from',
    'v_seller,p_kiosk,v_from');
  IF strpos(definition, 'package_id') > 0 THEN
    RAISE EXCEPTION 'Could not remove package from kiosk renewal function';
  END IF;
  EXECUTE definition;

  definition := pg_get_functiondef('flow.roll_subscriptions(date,uuid,timestamptz)'::regprocedure);
  IF strpos(definition, 'package_expires_at') = 0 THEN
    RAISE EXCEPTION 'Unexpected subscription rollover function; inspect installed migrations';
  END IF;
  EXECUTE replace(definition, 'package_expires_at', 'lease_expires_at');
END $migration$;

CREATE OR REPLACE FUNCTION flow.package_valid(p_seller uuid) RETURNS boolean
LANGUAGE sql STABLE AS $$
  SELECT EXISTS (
    SELECT 1 FROM identity.subscriptions sub
    WHERE sub.seller_id = p_seller AND sub.kiosk_id IS NOT NULL
      AND sub.status = 'ACTIVE'
      AND coalesce(sub.period_from_ts, sub.period_from::timestamp AT TIME ZONE 'UTC') <= public.app_now()
      AND coalesce(sub.period_to_ts, sub.period_to::timestamp AT TIME ZONE 'UTC') > public.app_now()
  );
$$;

-- Only a paid, active lease for this physical kiosk grants sales access.
CREATE OR REPLACE FUNCTION flow.kiosk_package_valid(p_kiosk uuid) RETURNS boolean
LANGUAGE sql STABLE AS $$
  SELECT EXISTS (
    SELECT 1
    FROM kiosk_ops.kiosks k
    JOIN identity.subscriptions sub ON sub.kiosk_id = k.id AND sub.seller_id = k.seller_id
    WHERE k.id = p_kiosk AND k.seller_id IS NOT NULL AND sub.status = 'ACTIVE'
      AND coalesce(sub.period_from_ts, sub.period_from::timestamp AT TIME ZONE 'UTC') <= public.app_now()
      AND coalesce(sub.period_to_ts, sub.period_to::timestamp AT TIME ZONE 'UTC') > public.app_now()
  );
$$;

-- Seller status is an aggregate of kiosk leases, never a separate paid plan.
CREATE OR REPLACE FUNCTION flow.refresh_seller_package(p_seller uuid) RETURNS text
LANGUAGE plpgsql AS $$
DECLARE
  v_now timestamptz := public.app_now();
  v_previous text;
  v_status text;
  v_expiry timestamptz;
BEGIN
  SELECT status INTO v_previous FROM identity.sellers WHERE id = p_seller FOR UPDATE;
  IF NOT FOUND THEN RETURN NULL; END IF;
  IF v_previous NOT IN ('APPROVED','ACTIVE','PAST_DUE') THEN RETURN v_previous; END IF;

  SELECT max(coalesce(period_to_ts, period_to::timestamp AT TIME ZONE 'UTC'))
    INTO v_expiry FROM identity.subscriptions
    WHERE seller_id = p_seller AND kiosk_id IS NOT NULL;
  v_status := CASE WHEN flow.package_valid(p_seller) THEN 'ACTIVE'
                   WHEN v_previous = 'APPROVED' THEN 'APPROVED'
                   ELSE 'PAST_DUE' END;
  UPDATE identity.sellers
     SET status = v_status,
         lease_expires_at = v_expiry::date,
         lease_expires_at_ts = v_expiry,
         updated_at = v_now
   WHERE id = p_seller;
  IF v_status <> v_previous THEN
    PERFORM flow.audit(NULL,
      CASE WHEN v_status = 'ACTIVE'
           THEN CASE WHEN v_previous = 'PAST_DUE' THEN 'SELLER_REACTIVATED' ELSE 'SELLER_ACTIVATED' END
           ELSE 'SELLER_PAST_DUE' END,
      'sellers', p_seller,
      jsonb_build_object('expires_at', v_expiry, 'from', v_previous));
  END IF;
  RETURN v_status;
END $$;

CREATE OR REPLACE FUNCTION flow.seller_slot_maintenance_auth(p_actor uuid, p_seller uuid, p_slot uuid)
RETURNS TABLE (actor_id uuid, actor_status text, actor_role text, actor_seller_id uuid,
  seller_status text, package_active boolean, assignment_active boolean)
LANGUAGE plpgsql AS $$
BEGIN
  RETURN QUERY
  SELECT u.id, u.status, u.role, u.seller_id, sel.status,
         coalesce(flow.kiosk_package_valid((SELECT sl.kiosk_id FROM kiosk_ops.slots sl WHERE sl.id = p_slot)), false),
         EXISTS(SELECT 1 FROM kiosk_ops.slot_assignments a
                WHERE a.slot_id = p_slot AND a.seller_id = p_seller AND a.status = 'ACTIVE')
  FROM identity.users u
  JOIN identity.sellers sel ON sel.id = u.seller_id
  WHERE u.id = p_actor AND u.seller_id = p_seller
  FOR SHARE OF u, sel;
END $$;

CREATE OR REPLACE FUNCTION flow.prevent_fixed_kiosk_application_price_change() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  IF OLD.pricing_mode = 'KIOSK_FIXED' AND
     (NEW.annual_fee IS DISTINCT FROM OLD.annual_fee
      OR NEW.payment_id IS DISTINCT FROM OLD.payment_id) THEN
    RAISE EXCEPTION 'Accepted whole-kiosk rental price and payment are immutable' USING ERRCODE = 'P0001';
  END IF;
  RETURN NEW;
END $$;
DROP TRIGGER IF EXISTS trg_fixed_kiosk_application_price_immutable ON kiosk_ops.kiosk_applications;
CREATE TRIGGER trg_fixed_kiosk_application_price_immutable
  BEFORE UPDATE OF annual_fee, payment_id ON kiosk_ops.kiosk_applications
  FOR EACH ROW EXECUTE FUNCTION flow.prevent_fixed_kiosk_application_price_change();

-- These SQL entry points belonged to seller-wide plans or retired price lists.
DROP FUNCTION IF EXISTS flow.register_seller(text,text,text,text,text,timestamptz);
DROP FUNCTION IF EXISTS flow.approve_seller(uuid,uuid,uuid,text,timestamptz);
DROP FUNCTION IF EXISTS flow.subscribe(uuid,uuid,integer,date,timestamptz);
DROP FUNCTION IF EXISTS flow.assign_slot(uuid,uuid,uuid,timestamptz);
DROP FUNCTION IF EXISTS flow.assign_kiosk(uuid,uuid,uuid,timestamptz);
DROP FUNCTION IF EXISTS flow.create_seller_kiosk_application(uuid,uuid,uuid,text,double precision,double precision);
DROP FUNCTION IF EXISTS flow.request_seller_kiosk_application(uuid,uuid,integer,integer,text,double precision,double precision,integer);
DROP FUNCTION IF EXISTS flow.request_kiosk_application(uuid,integer,integer,text,text,text,text,double precision,double precision,text,text,text,integer,uuid);
DROP FUNCTION IF EXISTS flow.set_kiosk_slot_pricing(uuid,bigint,bigint,integer);
-- Obsolete annual-onboarding entry point; current applications use
-- request_kiosk_inventory_application and snapshot the kiosk price directly.
DROP FUNCTION IF EXISTS flow.create_kiosk_application(uuid,uuid,text,text,text,text,double precision,double precision,text,text,text,timestamptz);

-- Stop if an installed business function still reads a package row or its FK.
DO $migration$
DECLARE remaining text;
BEGIN
  SELECT p.oid::regprocedure::text INTO remaining
  FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
  WHERE n.nspname = 'flow' AND p.prokind = 'f'
    AND pg_get_functiondef(p.oid) ~ 'identity[.]subscription_packages|[.]package_id|package_expires_at|[.]package_name'
  ORDER BY p.oid LIMIT 1;
  IF remaining IS NOT NULL THEN
    RAISE EXCEPTION 'Package dependency still exists in %; migration rolled back', remaining;
  END IF;
END $migration$;

-- Retire seller-wide contracts without deleting payment or ledger history.
DO $migration$
BEGIN
  IF EXISTS (
    SELECT 1 FROM identity.subscriptions sub
    JOIN payment.payments p ON p.id = sub.payment_id
    WHERE sub.kiosk_id IS NULL AND sub.status = 'PENDING_PAYMENT' AND p.status = 'SUCCEEDED'
  ) THEN
    RAISE EXCEPTION 'Paid seller-wide subscription has not been activated; reconcile its payment before retiring packages';
  END IF;
END $migration$;

UPDATE payment.payments p
SET status = 'CANCELLED', updated_at = public.app_now(),
    reason = coalesce(p.reason, 'SELLER_WIDE_PACKAGE_RETIRED')
FROM identity.subscriptions sub
WHERE p.id = sub.payment_id AND sub.kiosk_id IS NULL
  AND sub.status = 'PENDING_PAYMENT' AND p.status = 'PENDING';

UPDATE identity.subscriptions
SET status = CASE WHEN status = 'ACTIVE' THEN 'EXPIRED' ELSE 'CANCELLED' END,
    updated_at = public.app_now()
WHERE kiosk_id IS NULL AND status IN ('ACTIVE', 'PENDING_PAYMENT');

ALTER TABLE identity.sellers DROP COLUMN package_id;
ALTER TABLE identity.subscriptions DROP COLUMN package_id;
ALTER TABLE kiosk_ops.kiosk_applications DROP COLUMN package_id;
ALTER TABLE kiosk_ops.kiosk_applications DROP COLUMN package_name;
DROP TABLE identity.subscription_packages;

-- Recalculate seller status from kiosk leases after retiring seller-wide plans.
DO $migration$
DECLARE seller_row record;
BEGIN
  FOR seller_row IN
    SELECT id FROM identity.sellers
    WHERE status IN ('APPROVED','ACTIVE','PAST_DUE') ORDER BY id
  LOOP
    PERFORM flow.refresh_seller_package(seller_row.id);
  END LOOP;
END $migration$;

COMMIT;
