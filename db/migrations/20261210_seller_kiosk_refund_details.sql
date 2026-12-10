BEGIN;

-- Seller refund destinations are captured per rental application rather than
-- maintained as a mutable, Seller-wide bank profile. Customer onboarding keeps
-- its original bank snapshot columns and behavior.
ALTER TABLE kiosk_ops.kiosk_applications
  ALTER COLUMN bank_name DROP NOT NULL,
  ALTER COLUMN bank_holder DROP NOT NULL,
  ALTER COLUMN bank_account_no_enc DROP NOT NULL,
  ADD COLUMN IF NOT EXISTS refund_bank_name text,
  ADD COLUMN IF NOT EXISTS refund_bank_holder text,
  ADD COLUMN IF NOT EXISTS refund_bank_account_no_enc text,
  ADD COLUMN IF NOT EXISTS refund_contact_phone text,
  ADD COLUMN IF NOT EXISTS refund_details_submitted_at timestamptz;

-- Preserve the destinations already snapshotted for existing Seller leases.
UPDATE kiosk_ops.kiosk_applications
SET refund_bank_name = bank_name,
    refund_bank_holder = bank_holder,
    refund_bank_account_no_enc = bank_account_no_enc,
    refund_contact_phone = phone,
    refund_details_submitted_at = updated_at
WHERE seller_id IS NOT NULL
  AND bank_name IS NOT NULL
  AND bank_holder IS NOT NULL
  AND bank_account_no_enc IS NOT NULL
  AND refund_bank_name IS NULL;

ALTER TABLE kiosk_ops.kiosk_applications
  DROP CONSTRAINT IF EXISTS kiosk_applications_customer_bank_required_check,
  DROP CONSTRAINT IF EXISTS kiosk_applications_refund_destination_shape_check;

ALTER TABLE kiosk_ops.kiosk_applications
  ADD CONSTRAINT kiosk_applications_customer_bank_required_check
    CHECK (seller_id IS NOT NULL OR
      (bank_name IS NOT NULL AND bank_holder IS NOT NULL AND bank_account_no_enc IS NOT NULL)),
  ADD CONSTRAINT kiosk_applications_refund_destination_shape_check
    CHECK (
      (refund_bank_name IS NULL AND refund_bank_holder IS NULL
       AND refund_bank_account_no_enc IS NULL AND refund_contact_phone IS NULL
       AND refund_details_submitted_at IS NULL)
      OR
      (refund_bank_name IS NOT NULL AND refund_bank_holder IS NOT NULL
       AND refund_bank_account_no_enc IS NOT NULL AND refund_contact_phone IS NOT NULL
       AND refund_details_submitted_at IS NOT NULL)
    );

-- This setter was also used as a Seller-wide bank-profile writer. Rental refund
-- destinations are now captured on the application; legacy profile data stays
-- in place for historical reads and already-created withdrawal snapshots.
DROP FUNCTION IF EXISTS flow.set_seller_bank(uuid, uuid, text, text, text);

-- A Seller choosing a Manager-created rental offer no longer needs a stored
-- Seller bank profile to create the rental application.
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
    p_bank:=NULL; p_holder:=NULL; p_account:=NULL;
  END IF;
  IF EXISTS(SELECT 1 FROM kiosk_ops.kiosk_applications WHERE
      (customer_id=p_actor OR (p_seller IS NOT NULL AND seller_id=p_seller)) AND
      (status IN ('AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED','INSTALLING','AWAITING_HANDOVER')
       OR (p_seller IS NOT NULL AND status='REFUND_PENDING'))) THEN
    RAISE EXCEPTION 'An application is already in progress' USING ERRCODE='P0001';
  END IF;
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
     OR (p_seller IS NULL AND (nullif(btrim(p_bank),'') IS NULL OR nullif(btrim(p_holder),'') IS NULL OR nullif(p_account,'') IS NULL)) THEN
    RAISE EXCEPTION 'Shop, kiosk location or required bank profile is incomplete' USING ERRCODE='22023';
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
      nullif(btrim(p_bank),''),nullif(btrim(p_holder),''),nullif(p_account,''),'AWAITING_PAYMENT','Kiosk '||k.code,v_fee,v_walk,v_pre,v_total,
      'KIOSK_FIXED',v_payment,k.id);
  PERFORM flow.audit(p_actor,'KIOSK_RENTAL_REQUESTED','kiosk_applications',result,
    jsonb_build_object('seller',p_seller,'kiosk',k.id,'walk_in_slots',v_walk,'preorder_slots',v_pre,
      'total_slots',v_total,'annual_rental_price',v_fee,'payment',v_payment));
  RETURN result;
END $$;

DROP FUNCTION IF EXISTS flow.kiosk_application_cancel(uuid, uuid, text, timestamptz);
CREATE FUNCTION flow.kiosk_application_cancel(
  p_app_id uuid,
  p_actor uuid,
  p_reason text,
  p_refund_bank_name text DEFAULT NULL,
  p_refund_bank_holder text DEFAULT NULL,
  p_refund_account_enc text DEFAULT NULL,
  p_refund_contact_phone text DEFAULT NULL,
  p_now timestamptz DEFAULT NULL
) RETURNS text LANGUAGE plpgsql AS $$
DECLARE
  v_now timestamptz := flow.tick(p_now);
  app kiosk_ops.kiosk_applications;
  u identity.users;
  p payment.payments;
  j uuid := public.uuid_v7();
BEGIN
  SELECT * INTO app FROM kiosk_ops.kiosk_applications WHERE id = p_app_id FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Đơn đăng ký % không tồn tại', p_app_id; END IF;
  SELECT * INTO u FROM identity.users WHERE id = p_actor;
  IF NOT FOUND OR app.customer_id IS DISTINCT FROM p_actor OR u.status <> 'ACTIVE' THEN
    RAISE EXCEPTION 'Từ chối quyền truy cập' USING ERRCODE = '42501';
  END IF;
  IF app.seller_id IS NULL AND u.role <> 'CUSTOMER' THEN
    RAISE EXCEPTION 'Hồ sơ này thuộc tài khoản CUSTOMER' USING ERRCODE = '42501';
  ELSIF app.seller_id IS NOT NULL AND (u.role <> 'SELLER' OR u.seller_id IS DISTINCT FROM app.seller_id) THEN
    RAISE EXCEPTION 'Hồ sơ này thuộc Seller khác' USING ERRCODE = '42501';
  END IF;

  IF app.status = 'AWAITING_PAYMENT' THEN
    UPDATE kiosk_ops.kiosk_applications SET status = 'CANCELLED', review_note = p_reason, updated_at = v_now WHERE id = app.id;
    IF app.payment_id IS NOT NULL THEN
      UPDATE payment.payments SET status = 'CANCELLED', updated_at = v_now WHERE id = app.payment_id AND status = 'PENDING';
    END IF;
    PERFORM flow.audit(p_actor, 'KIOSK_APPLICATION_CANCELLED_UNPAID', 'kiosk_applications', app.id, jsonb_build_object('reason', p_reason));
    RETURN 'CANCELLED';
  ELSIF app.status = 'PAID_REVIEW' THEN
    IF app.seller_id IS NOT NULL THEN
      IF nullif(btrim(p_refund_bank_name),'') IS NULL OR length(btrim(p_refund_bank_name)) > 120
         OR nullif(btrim(p_refund_bank_holder),'') IS NULL OR length(btrim(p_refund_bank_holder)) > 120
         OR p_refund_account_enc IS NULL
         OR p_refund_contact_phone IS NULL
         OR p_refund_contact_phone !~ '^(0[35789][0-9]{8}|\+84[35789][0-9]{8})$' THEN
        RAISE EXCEPTION 'Seller phải cung cấp ngân hàng, chủ tài khoản, số tài khoản và số điện thoại liên hệ để yêu cầu hoàn tiền' USING ERRCODE = '22023';
      END IF;
      UPDATE kiosk_ops.kiosk_applications
      SET status = 'REFUND_PENDING', review_note = p_reason,
          refund_bank_name = btrim(p_refund_bank_name),
          refund_bank_holder = upper(btrim(p_refund_bank_holder)),
          refund_bank_account_no_enc = p_refund_account_enc,
          refund_contact_phone = btrim(p_refund_contact_phone),
          refund_details_submitted_at = v_now,
          updated_at = v_now
      WHERE id = app.id;
    ELSE
      UPDATE kiosk_ops.kiosk_applications SET status = 'REFUND_PENDING', review_note = p_reason, updated_at = v_now WHERE id = app.id;
    END IF;
    SELECT * INTO p FROM payment.payments WHERE id = app.payment_id;
    IF p.id IS NOT NULL THEN
      INSERT INTO payment.payments (kind, purpose, parent_payment_id, gateway, idempotency_key, amount, status, approved_by, reason)
      VALUES ('REFUND', 'KIOSK_APPLICATION', p.id, 'MANUAL', 'cancel-app-' || p.id, p.amount, 'PENDING', flow.sys_user(), coalesce(p_reason, 'SELLER_OR_CUSTOMER_VOLUNTARY_CANCEL'))
      ON CONFLICT DO NOTHING;
      INSERT INTO payment.ledger_entries (journal_id, account, seller_id, amount, ref_type, ref_id, memo) VALUES
        (j, 'PLATFORM_SUBSCRIPTION', NULL, p.amount, 'REFUND', p.id, 'Hoàn tiền hồ sơ thuê kiosk đã thanh toán'),
        (j, 'REFUND_CLEARING', NULL, -p.amount, 'REFUND', p.id, 'Phải hoàn lại theo đích hoàn đã lưu trong hồ sơ');
    END IF;
    PERFORM flow.audit(p_actor, 'KIOSK_APPLICATION_REFUND_REQUESTED', 'kiosk_applications', app.id, jsonb_build_object('reason', p_reason));
    RETURN 'REFUND_PENDING';
  ELSE
    RAISE EXCEPTION 'Đơn đăng ký đã được xác nhận, không thể tự hủy' USING ERRCODE = 'P0001';
  END IF;
END $$;

CREATE OR REPLACE FUNCTION flow.set_kiosk_application_refund_destination(
  p_app_id uuid,
  p_actor uuid,
  p_bank_name text,
  p_bank_holder text,
  p_account_enc text,
  p_contact_phone text,
  p_now timestamptz DEFAULT NULL
) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
  v_now timestamptz := flow.tick(p_now);
  app kiosk_ops.kiosk_applications;
  u identity.users;
BEGIN
  SELECT * INTO app FROM kiosk_ops.kiosk_applications WHERE id = p_app_id FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Đơn thuê kiosk không tồn tại' USING ERRCODE = 'P0001'; END IF;
  SELECT * INTO u FROM identity.users WHERE id = p_actor;
  IF NOT FOUND OR app.customer_id IS DISTINCT FROM p_actor OR app.seller_id IS NULL
     OR u.status <> 'ACTIVE' OR u.role <> 'SELLER' OR u.seller_id IS DISTINCT FROM app.seller_id THEN
    RAISE EXCEPTION 'Từ chối quyền truy cập hồ sơ thuê' USING ERRCODE = '42501';
  END IF;
  IF app.status <> 'REFUND_PENDING' THEN
    RAISE EXCEPTION 'Chỉ bổ sung thông tin khi hồ sơ đang chờ hoàn tiền' USING ERRCODE = 'P0001';
  END IF;
  IF app.refund_approved_by IS NOT NULL THEN
    RAISE EXCEPTION 'Không thể đổi đích hoàn sau khi Admin đã duyệt' USING ERRCODE = 'P0001';
  END IF;
  IF nullif(btrim(p_bank_name),'') IS NULL OR length(btrim(p_bank_name)) > 120
     OR nullif(btrim(p_bank_holder),'') IS NULL OR length(btrim(p_bank_holder)) > 120
     OR p_account_enc IS NULL OR p_contact_phone IS NULL
     OR p_contact_phone !~ '^(0[35789][0-9]{8}|\+84[35789][0-9]{8})$' THEN
    RAISE EXCEPTION 'Cần đầy đủ ngân hàng, chủ tài khoản, số tài khoản và số điện thoại liên hệ' USING ERRCODE = '22023';
  END IF;
  UPDATE kiosk_ops.kiosk_applications
  SET refund_bank_name = btrim(p_bank_name),
      refund_bank_holder = upper(btrim(p_bank_holder)),
      refund_bank_account_no_enc = p_account_enc,
      refund_contact_phone = btrim(p_contact_phone),
      refund_details_submitted_at = v_now,
      updated_at = v_now
  WHERE id = app.id;
  PERFORM flow.audit(p_actor, 'KIOSK_REFUND_DESTINATION_SUBMITTED', 'kiosk_applications', app.id,
    jsonb_build_object('destination_submitted', true));
END $$;

CREATE OR REPLACE FUNCTION flow.kiosk_application_refund_approve(
  p_app_id uuid, p_actor uuid, p_now timestamptz DEFAULT NULL
) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
  v_now timestamptz := flow.tick(p_now);
  app kiosk_ops.kiosk_applications;
BEGIN
  PERFORM flow.require_active_admin(p_actor);
  SELECT * INTO app FROM kiosk_ops.kiosk_applications WHERE id = p_app_id FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Đơn đăng ký % không tồn tại', p_app_id; END IF;
  IF app.status <> 'REFUND_PENDING' THEN
    RAISE EXCEPTION 'Đơn đăng ký không ở trạng thái chờ hoàn tiền (hiện tại: %)', app.status USING ERRCODE = 'P0001';
  END IF;
  IF app.seller_id IS NOT NULL AND (
       app.refund_bank_name IS NULL
       OR app.refund_bank_holder IS NULL
       OR app.refund_bank_account_no_enc IS NULL
       OR app.refund_contact_phone IS NULL) THEN
    RAISE EXCEPTION 'Seller chưa cung cấp đầy đủ thông tin nhận hoàn tiền' USING ERRCODE = 'P0001';
  END IF;

  UPDATE kiosk_ops.kiosk_applications SET refund_approved_by = p_actor, updated_at = v_now WHERE id = app.id;
  UPDATE payment.payments SET approved_by = p_actor, updated_at = v_now WHERE parent_payment_id = app.payment_id AND kind = 'REFUND';
  PERFORM flow.audit(p_actor, 'KIOSK_APPLICATION_REFUND_APPROVED', 'kiosk_applications', app.id, jsonb_build_object('approved_by', p_actor));
END $$;

COMMIT;
