-- New leases and renewals use the annual price of the whole physical kiosk.
-- Existing package/slot-priced applications and subscription snapshots stay intact.
BEGIN;

CREATE OR REPLACE FUNCTION flow.prevent_rented_kiosk_price_change() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  IF NEW.annual_rental_price IS NOT DISTINCT FROM OLD.annual_rental_price THEN
    RETURN NEW;
  END IF;
  IF OLD.seller_id IS NOT NULL OR NEW.seller_id IS NOT NULL
     OR EXISTS (
       SELECT 1 FROM kiosk_ops.kiosk_applications a
       WHERE a.assigned_kiosk_id = OLD.id
         AND a.status IN ('AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED',
                          'INSTALLING','AWAITING_HANDOVER','ACTIVE','REFUND_PENDING')
     ) THEN
    RAISE EXCEPTION 'Kiosk rental price cannot change while reserved or rented'
      USING ERRCODE = 'P0001';
  END IF;
  RETURN NEW;
END $$;

DROP TRIGGER IF EXISTS trg_rented_kiosk_price_immutable ON kiosk_ops.kiosks;
CREATE TRIGGER trg_rented_kiosk_price_immutable
  BEFORE UPDATE OF annual_rental_price ON kiosk_ops.kiosks
  FOR EACH ROW EXECUTE FUNCTION flow.prevent_rented_kiosk_price_change();

CREATE OR REPLACE FUNCTION flow.prevent_fixed_kiosk_application_price_change() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  IF OLD.pricing_mode = 'KIOSK_FIXED' AND
     (NEW.annual_fee IS DISTINCT FROM OLD.annual_fee
      OR NEW.package_id IS DISTINCT FROM OLD.package_id
      OR NEW.payment_id IS DISTINCT FROM OLD.payment_id) THEN
    RAISE EXCEPTION 'Accepted whole-kiosk rental price and payment are immutable'
      USING ERRCODE = 'P0001';
  END IF;
  RETURN NEW;
END $$;

DROP TRIGGER IF EXISTS trg_fixed_kiosk_application_price_immutable ON kiosk_ops.kiosk_applications;
CREATE TRIGGER trg_fixed_kiosk_application_price_immutable
  BEFORE UPDATE OF annual_fee, package_id, payment_id ON kiosk_ops.kiosk_applications
  FOR EACH ROW EXECUTE FUNCTION flow.prevent_fixed_kiosk_application_price_change();

-- The legacy global price list is retained for historic snapshots only.
CREATE OR REPLACE FUNCTION flow.set_kiosk_slot_pricing(
  p_actor uuid, p_walk bigint, p_pre bigint, p_expected integer
) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
  RAISE EXCEPTION 'Slot pricing is retired; set the annual price on each inventory kiosk'
    USING ERRCODE = '55000';
END $$;

CREATE OR REPLACE FUNCTION flow.request_kiosk_application(
  p_actor uuid,p_walk integer,p_pre integer,p_shop text,p_phone text,p_email text,
  p_address text,p_lat double precision,p_lon double precision,p_bank text,
  p_holder text,p_account text,p_pricing_version integer,p_seller uuid DEFAULT NULL
) RETURNS uuid LANGUAGE plpgsql AS $$
BEGIN
  RAISE EXCEPTION 'Slot-priced applications are retired; select a priced inventory kiosk'
    USING ERRCODE = '55000';
END $$;

CREATE OR REPLACE FUNCTION flow.request_kiosk_renewal(p_actor uuid, p_kiosk uuid)
RETURNS uuid LANGUAGE plpgsql AS $$
DECLARE
  v_now timestamptz := public.app_now();
  v_seller uuid;
  v_kiosk kiosk_ops.kiosks;
  v_latest identity.subscriptions;
  v_amount bigint;
  v_from timestamptz;
  v_to timestamptz;
  v_sub uuid := public.uuid_v7();
  v_payment uuid := public.uuid_v7();
BEGIN
  SELECT u.seller_id INTO v_seller FROM identity.users u
  JOIN identity.sellers s ON s.id = u.seller_id
  WHERE u.id = p_actor AND u.role = 'SELLER' AND u.status = 'ACTIVE'
    AND s.status IN ('ACTIVE','PAST_DUE') FOR SHARE OF u,s;
  IF v_seller IS NULL THEN
    RAISE EXCEPTION 'Seller not eligible for renewal' USING ERRCODE = '42501';
  END IF;

  SELECT * INTO v_kiosk FROM kiosk_ops.kiosks k
  WHERE k.id = p_kiosk AND k.seller_id = v_seller AND k.status <> 'DISABLED' FOR UPDATE;
  IF NOT FOUND THEN
    RAISE EXCEPTION 'Kiosk does not belong to Seller' USING ERRCODE = '42501';
  END IF;
  IF EXISTS (SELECT 1 FROM identity.subscriptions WHERE kiosk_id = p_kiosk AND status = 'PENDING_PAYMENT') THEN
    RAISE EXCEPTION 'Renewal is already awaiting payment' USING ERRCODE = '23505';
  END IF;
  SELECT * INTO v_latest FROM identity.subscriptions
  WHERE kiosk_id = p_kiosk AND seller_id = v_seller AND status IN ('ACTIVE','EXPIRED')
  ORDER BY coalesce(period_to_ts,period_to::timestamp AT TIME ZONE 'UTC') DESC, id DESC LIMIT 1;
  IF NOT FOUND THEN
    RAISE EXCEPTION 'Kiosk has no previous lease' USING ERRCODE = '22023';
  END IF;

  -- Older rented kiosks may have no offer price. Keep their latest agreed yearly
  -- amount rather than deriving a new fee from the retired per-slot price list.
  v_amount := coalesce(v_kiosk.annual_rental_price, v_latest.price);
  IF v_amount IS NULL OR v_amount NOT BETWEEN 1 AND 9007199254740991 THEN
    RAISE EXCEPTION 'Kiosk annual rental price is not configured' USING ERRCODE = '55000';
  END IF;

  v_from := greatest(v_now, coalesce(v_latest.period_to_ts,v_latest.period_to::timestamp AT TIME ZONE 'UTC'));
  v_to := v_from + interval '1 year';
  INSERT INTO identity.subscriptions
    (id,seller_id,kiosk_id,package_id,period_from,period_to,period_from_ts,period_to_ts,price,status,payment_id)
  VALUES (v_sub,v_seller,p_kiosk,v_latest.package_id,v_from::date,v_to::date,v_from,v_to,
          v_amount,'PENDING_PAYMENT',v_payment);
  INSERT INTO payment.payments
    (id,kind,purpose,subscription_id,gateway,idempotency_key,amount,status)
  VALUES (v_payment,'CHARGE','SUBSCRIPTION',v_sub,'PAYOS','kiosk-renewal-'||v_sub::text,
          v_amount,'PENDING');
  PERFORM flow.audit(p_actor,'KIOSK_RENEWAL_REQUESTED','subscriptions',v_sub,
    jsonb_build_object('kiosk_id',p_kiosk,'seller_id',v_seller,'annual_rental_price',v_amount,
      'price_source',CASE WHEN v_kiosk.annual_rental_price IS NULL THEN 'PREVIOUS_LEASE' ELSE 'KIOSK_OFFER' END,
      'period_from',v_from,'period_to',v_to));
  RETURN v_sub;
END $$;

COMMIT;
