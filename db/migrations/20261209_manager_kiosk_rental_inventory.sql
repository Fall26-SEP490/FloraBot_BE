-- Manager creates priced kiosk inventory before rental applications.
-- Application and payment amounts snapshot the selected kiosk's annual total price.
BEGIN;

ALTER TABLE kiosk_ops.kiosks
  ADD COLUMN IF NOT EXISTS annual_rental_price bigint;
ALTER TABLE kiosk_ops.kiosks
  DROP CONSTRAINT IF EXISTS kiosks_annual_rental_price_check;
ALTER TABLE kiosk_ops.kiosks
  ADD CONSTRAINT kiosks_annual_rental_price_check
  CHECK (annual_rental_price IS NULL OR annual_rental_price BETWEEN 1 AND 9007199254740991);

ALTER TABLE kiosk_ops.kiosk_applications
  DROP CONSTRAINT IF EXISTS chk_requested_kiosk_layout;
ALTER TABLE kiosk_ops.kiosk_applications
  ADD CONSTRAINT chk_requested_kiosk_layout CHECK (
    pricing_mode IN ('PACKAGE','SLOT_PRICING','KIOSK_FIXED') AND
    (pricing_mode = 'PACKAGE' OR (
      walk_in_slots IS NOT NULL AND preorder_slots IS NOT NULL AND total_slots IS NOT NULL
      AND walk_in_slots BETWEEN 0 AND 50 AND preorder_slots BETWEEN 0 AND 50
      AND total_slots BETWEEN 1 AND 50 AND walk_in_slots + preorder_slots = total_slots
      AND annual_fee IS NOT NULL AND annual_fee BETWEEN 1 AND 9007199254740991
      AND (pricing_mode <> 'SLOT_PRICING' OR (
        walk_in_annual_price IS NOT NULL AND walk_in_annual_price > 0
        AND preorder_annual_price IS NOT NULL AND preorder_annual_price > 0
        AND pricing_version IS NOT NULL AND pricing_version > 0
      ))
    ))
  );

-- Keep legacy application snapshots intact; new selections reserve a kiosk as soon as
-- the unpaid application is created so concurrent renters cannot take the same offer.
CREATE UNIQUE INDEX IF NOT EXISTS uq_kiosk_applications_reserved_inventory
  ON kiosk_ops.kiosk_applications(assigned_kiosk_id)
  WHERE assigned_kiosk_id IS NOT NULL AND status IN (
    'AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED','INSTALLING',
    'AWAITING_HANDOVER','ACTIVE','REFUND_PENDING'
  );

CREATE OR REPLACE FUNCTION flow.enroll_manager_rental_kiosk(
  p_code text, p_name text, p_hw text, p_mqtt text, p_region text,
  p_address text, p_lat double precision, p_lon double precision,
  p_walk integer, p_pre integer, p_price bigint, p_hash text, p_actor uuid
) RETURNS uuid LANGUAGE plpgsql AS $$
DECLARE
  result uuid := public.uuid_v7();
  i integer;
BEGIN
  PERFORM flow.require_operations_manager(p_actor);
  IF nullif(btrim(p_code),'') IS NULL OR length(btrim(p_code)) NOT BETWEEN 2 AND 50
     OR nullif(btrim(p_name),'') IS NULL OR length(btrim(p_name)) > 120
     OR nullif(btrim(p_hw),'') IS NULL OR length(btrim(p_hw)) NOT BETWEEN 2 AND 64
     OR p_hash IS NULL OR length(p_hash) <> 64
     OR nullif(btrim(p_address),'') IS NULL OR length(btrim(p_address)) > 200
     OR p_lat IS NULL OR p_lat NOT BETWEEN -90 AND 90
     OR p_lon IS NULL OR p_lon NOT BETWEEN -180 AND 180
     OR p_walk IS NULL OR p_pre IS NULL OR p_walk NOT BETWEEN 0 AND 50
     OR p_pre NOT BETWEEN 0 AND 50 OR p_walk+p_pre NOT BETWEEN 1 AND 50
     OR p_price IS NULL OR p_price NOT BETWEEN 1 AND 9007199254740991 THEN
    RAISE EXCEPTION 'Invalid kiosk details, layout or annual rental price' USING ERRCODE='22023';
  END IF;
  INSERT INTO kiosk_ops.kiosks(id,code,name,address,region,latitude,longitude,hardware_id,mqtt_client_id,
      status,api_key_hash,annual_rental_price)
  VALUES(result,btrim(p_code),btrim(p_name),btrim(p_address),coalesce(nullif(btrim(p_region),''),'HCM'),
      p_lat,p_lon,btrim(p_hw),coalesce(nullif(btrim(p_mqtt),''),'esp32-'||btrim(p_hw)),
      'OFFLINE',p_hash,p_price);
  FOR i IN 1..(p_walk+p_pre) LOOP
    INSERT INTO kiosk_ops.slots(kiosk_id,slot_code,zone,relay_channel,status)
    VALUES(result,'S'||lpad(i::text,2,'0'),CASE WHEN i<=p_walk THEN 'WALK_IN' ELSE 'PREORDER' END,i-1,'FREE');
  END LOOP;
  PERFORM flow.audit(p_actor,'KIOSK_RENTAL_OFFER_CREATED','kiosks',result,
    jsonb_build_object('walk_in_slots',p_walk,'preorder_slots',p_pre,'annual_rental_price',p_price));
  RETURN result;
END $$;

CREATE OR REPLACE FUNCTION flow.request_kiosk_inventory_application(
  p_actor uuid,p_kiosk_id uuid,p_shop text,p_phone text,p_email text,
  p_bank text,p_holder text,p_account text,p_seller uuid DEFAULT NULL
) RETURNS uuid LANGUAGE plpgsql AS $$
DECLARE
  u identity.users; s identity.sellers; k kiosk_ops.kiosks;
  result uuid := public.uuid_v7(); v_package uuid; v_payment uuid := public.uuid_v7();
  v_walk integer; v_pre integer; v_total integer; v_fee bigint;
BEGIN
  IF p_kiosk_id IS NULL THEN RAISE EXCEPTION 'Kiosk is required' USING ERRCODE='22023'; END IF;
  PERFORM pg_advisory_xact_lock(hashtextextended('requested-kiosk:'||coalesce(p_seller,p_actor)::text,0));
  SELECT * INTO u FROM identity.users WHERE id=p_actor FOR UPDATE;
  IF NOT FOUND OR u.status<>'ACTIVE' OR (p_seller IS NULL AND u.role<>'CUSTOMER')
     OR (p_seller IS NOT NULL AND (u.role<>'SELLER' OR u.seller_id IS DISTINCT FROM p_seller)) THEN
    RAISE EXCEPTION 'Application owner is not permitted' USING ERRCODE='42501';
  END IF;
  IF p_seller IS NOT NULL THEN
    SELECT * INTO s FROM identity.sellers WHERE id=p_seller FOR UPDATE;
    IF NOT FOUND OR s.status NOT IN ('ACTIVE','PAST_DUE') THEN
      RAISE EXCEPTION 'Seller is not eligible to request a kiosk' USING ERRCODE='42501';
    END IF;
    p_shop:=s.shop_name; p_phone:=s.phone;
    p_email:=coalesce(nullif(btrim(s.contact_email),''),nullif(btrim(u.email),''));
    p_bank:=s.bank_name; p_holder:=s.bank_holder; p_account:=s.bank_account_no_enc;
  END IF;
  IF EXISTS(SELECT 1 FROM kiosk_ops.kiosk_applications WHERE
      (customer_id=p_actor OR (p_seller IS NOT NULL AND seller_id=p_seller)) AND
      (status IN ('AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED','INSTALLING','AWAITING_HANDOVER')
       OR (p_seller IS NOT NULL AND status='REFUND_PENDING'))) THEN
    RAISE EXCEPTION 'An application is already in progress' USING ERRCODE='P0001';
  END IF;
  -- Serialize all attempts to reserve this kiosk, including against inventory listing races.
  PERFORM pg_advisory_xact_lock(hashtextextended('kiosk-reserve:'||p_kiosk_id::text,0));
  SELECT * INTO k FROM kiosk_ops.kiosks WHERE id=p_kiosk_id FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Kiosk offer was not found' USING ERRCODE='P0002'; END IF;
  IF k.annual_rental_price IS NULL OR k.annual_rental_price<=0 OR k.seller_id IS NOT NULL
     OR k.status IN ('DISABLED','MAINTENANCE') OR k.requested_application_id IS NOT NULL THEN
    RAISE EXCEPTION 'Kiosk is not available for rent' USING ERRCODE='P0001';
  END IF;
  IF EXISTS(SELECT 1 FROM kiosk_ops.kiosk_applications WHERE assigned_kiosk_id=k.id
      AND status IN ('AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED','INSTALLING','AWAITING_HANDOVER','ACTIVE','REFUND_PENDING')) THEN
    RAISE EXCEPTION 'Kiosk is already reserved by another application' USING ERRCODE='P0001';
  END IF;
  SELECT count(*) FILTER(WHERE zone='WALK_IN'),count(*) FILTER(WHERE zone='PREORDER'),count(*)
    INTO v_walk,v_pre,v_total FROM kiosk_ops.slots WHERE kiosk_id=k.id;
  IF v_total NOT BETWEEN 1 AND 50 OR v_walk+v_pre<>v_total THEN
    RAISE EXCEPTION 'Kiosk layout is incomplete' USING ERRCODE='P0001';
  END IF;
  IF EXISTS(SELECT 1 FROM kiosk_ops.slots sl WHERE sl.kiosk_id=k.id AND
      (sl.status<>'FREE' OR sl.current_seller_id IS NOT NULL OR sl.bouquet_id IS NOT NULL OR
       sl.hold_until IS NOT NULL OR sl.hold_order_id IS NOT NULL OR
       EXISTS(SELECT 1 FROM kiosk_ops.slot_assignments a WHERE a.slot_id=sl.id AND a.status='ACTIVE'))) THEN
    RAISE EXCEPTION 'Kiosk has a slot that is not available' USING ERRCODE='P0001';
  END IF;
  IF nullif(btrim(p_shop),'') IS NULL OR nullif(btrim(p_phone),'') IS NULL OR nullif(btrim(p_email),'') IS NULL
     OR nullif(btrim(k.address),'') IS NULL OR k.latitude IS NULL OR k.longitude IS NULL
     OR nullif(btrim(p_bank),'') IS NULL OR nullif(btrim(p_holder),'') IS NULL OR nullif(p_account,'') IS NULL THEN
    RAISE EXCEPTION 'Shop, kiosk location or bank profile is incomplete' USING ERRCODE='22023';
  END IF;
  v_fee:=k.annual_rental_price;
  INSERT INTO identity.subscription_packages(name,monthly_fee,annual_fee,max_slots,walk_in_slots,preorder_slots,billing_cycle,status)
    VALUES('Kiosk offer '||k.code||' '||result::text,0,v_fee,v_total,v_walk,v_pre,'ANNUAL','INACTIVE') RETURNING id INTO v_package;
  INSERT INTO payment.payments(id,kind,purpose,amount,gateway,idempotency_key,status)
    VALUES(v_payment,'CHARGE','KIOSK_APPLICATION',v_fee,'PAYOS','kiosk-app-'||result::text,'PENDING');
  INSERT INTO kiosk_ops.kiosk_applications(id,customer_id,seller_id,package_id,shop_name,phone,contact_email,
      installation_address,latitude,longitude,bank_name,bank_holder,bank_account_no_enc,status,
      package_name,annual_fee,walk_in_slots,preorder_slots,total_slots,pricing_mode,payment_id,assigned_kiosk_id)
    VALUES(result,p_actor,p_seller,v_package,btrim(p_shop),btrim(p_phone),lower(btrim(p_email)),k.address,k.latitude,k.longitude,
      btrim(p_bank),btrim(p_holder),p_account,'AWAITING_PAYMENT','Kiosk '||k.code,v_fee,v_walk,v_pre,v_total,
      'KIOSK_FIXED',v_payment,k.id);
  PERFORM flow.audit(p_actor,'KIOSK_RENTAL_REQUESTED','kiosk_applications',result,
    jsonb_build_object('seller',p_seller,'kiosk',k.id,'walk_in_slots',v_walk,'preorder_slots',v_pre,
      'total_slots',v_total,'annual_rental_price',v_fee,'payment',v_payment));
  RETURN result;
END $$;

CREATE OR REPLACE FUNCTION flow.request_seller_kiosk_inventory_application(
  p_actor uuid,p_seller uuid,p_kiosk_id uuid
) RETURNS uuid LANGUAGE plpgsql AS $$
BEGIN
  RETURN flow.request_kiosk_inventory_application(p_actor,p_kiosk_id,NULL,NULL,NULL,NULL,NULL,NULL,p_seller);
END $$;

CREATE OR REPLACE FUNCTION flow.prevent_requested_layout_change() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  IF OLD.pricing_mode IN ('SLOT_PRICING','KIOSK_FIXED') AND
    (NEW.walk_in_slots IS DISTINCT FROM OLD.walk_in_slots OR
     NEW.preorder_slots IS DISTINCT FROM OLD.preorder_slots OR
     NEW.total_slots IS DISTINCT FROM OLD.total_slots OR NEW.pricing_mode IS DISTINCT FROM OLD.pricing_mode) THEN
    RAISE EXCEPTION 'Requested slot counts are fixed when the rental application is submitted' USING ERRCODE='42501';
  END IF;
  RETURN NEW;
END $$;

CREATE OR REPLACE FUNCTION flow.prevent_fixed_offer_kiosk_reassignment() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  IF OLD.pricing_mode='KIOSK_FIXED' AND NEW.assigned_kiosk_id IS DISTINCT FROM OLD.assigned_kiosk_id THEN
    RAISE EXCEPTION 'A kiosk-fixed rental application cannot be reassigned to a different kiosk' USING ERRCODE='42501';
  END IF;
  RETURN NEW;
END $$;
DROP TRIGGER IF EXISTS trg_fixed_offer_kiosk_immutable ON kiosk_ops.kiosk_applications;
CREATE TRIGGER trg_fixed_offer_kiosk_immutable
  BEFORE UPDATE OF assigned_kiosk_id ON kiosk_ops.kiosk_applications
  FOR EACH ROW EXECUTE FUNCTION flow.prevent_fixed_offer_kiosk_reassignment();

COMMIT;
