-- After 20261218_1630_lease_collection_windows.sql. Existing bank snapshots are retained.
BEGIN;
SET LOCAL lock_timeout = '5s';
ALTER TABLE kiosk_ops.kiosk_applications
 DROP CONSTRAINT IF EXISTS kiosk_applications_customer_bank_required_check,
 DROP CONSTRAINT IF EXISTS kiosk_applications_customer_bank_shape_check,
 ADD CONSTRAINT kiosk_applications_customer_bank_shape_check CHECK (
   seller_id IS NOT NULL OR num_nonnulls(bank_name, bank_holder, bank_account_no_enc) IN (0,3));

-- Keep later site-specific layout and pricing changes intact.
DO $migration$
DECLARE
  definition text := pg_get_functiondef('flow.request_kiosk_inventory_application(uuid,uuid,text,text,text,text,text,text,uuid)'::regprocedure);
  guard text := $old$OR (p_seller IS NULL AND (nullif(btrim(p_bank),'') IS NULL OR nullif(btrim(p_holder),'') IS NULL OR nullif(p_account,'') IS NULL))$old$;
BEGIN
  IF strpos(definition,guard)>0 THEN
    EXECUTE replace(replace(definition,guard,''),'Shop, kiosk location or required bank profile is incomplete','Shop or kiosk location is incomplete');
  ELSIF strpos(definition,'Shop or kiosk location is incomplete')=0 THEN
    RAISE EXCEPTION 'Unknown rental application function. Check earlier migrations.';
  END IF;
END $migration$;

CREATE OR REPLACE FUNCTION flow.kiosk_application_refund_approve(
  p_app_id uuid, p_actor uuid, p_expected_bank text, p_expected_holder text,
  p_expected_personal_cipher text, p_expected_phone text, p_refund_cipher text,
  p_now timestamptz DEFAULT NULL
) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
  v_now timestamptz := flow.tick(p_now);
  app kiosk_ops.kiosk_applications;
  owner identity.users;
  profile identity.user_profiles;
BEGIN
  PERFORM flow.require_operations_manager(p_actor);
  SELECT * INTO app FROM kiosk_ops.kiosk_applications WHERE id = p_app_id FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Đơn đăng ký % không tồn tại', p_app_id; END IF;
  IF app.status <> 'REFUND_PENDING' THEN
    RAISE EXCEPTION 'Đơn đăng ký không ở trạng thái chờ hoàn tiền (hiện tại: %)', app.status USING ERRCODE = 'P0001';
  END IF;
  IF app.refund_approved_by IS NOT NULL THEN
    RAISE EXCEPTION 'Khoản hoàn đã được duyệt' USING ERRCODE = 'P0001';
  END IF;

  IF app.seller_id IS NOT NULL OR app.bank_account_no_enc IS NULL THEN
    SELECT * INTO owner FROM identity.users WHERE id = app.customer_id FOR SHARE;
    SELECT * INTO profile FROM identity.user_profiles WHERE user_id = app.customer_id FOR SHARE;
    IF owner.id IS NULL OR owner.role IS DISTINCT FROM (CASE WHEN app.seller_id IS NULL THEN 'CUSTOMER' ELSE 'SELLER' END) OR owner.status <> 'ACTIVE'
       OR owner.seller_id IS DISTINCT FROM app.seller_id OR profile.user_id IS NULL
       OR nullif(btrim(profile.bank_name),'') IS NULL
       OR nullif(btrim(profile.account_holder),'') IS NULL
       OR nullif(btrim(profile.account_encrypted),'') IS NULL
       OR profile.account_last4 IS NULL
       OR owner.phone IS NULL
       OR owner.phone !~ '^(0[35789][0-9]{8}|\+84[35789][0-9]{8})$'
       OR nullif(btrim(p_refund_cipher),'') IS NULL THEN
      RAISE EXCEPTION 'Người thuê chưa có đủ tài khoản và số điện thoại trong hồ sơ cá nhân'
        USING ERRCODE = 'P0001';
    END IF;
    IF profile.bank_name IS DISTINCT FROM p_expected_bank
       OR profile.account_holder IS DISTINCT FROM p_expected_holder
       OR profile.account_encrypted IS DISTINCT FROM p_expected_personal_cipher
       OR owner.phone IS DISTINCT FROM p_expected_phone THEN
      RAISE EXCEPTION 'Hồ sơ cá nhân đã thay đổi; tải lại thông tin rồi duyệt lại'
        USING ERRCODE = 'P0001';
    END IF;
    UPDATE kiosk_ops.kiosk_applications
    SET refund_bank_name = profile.bank_name,
        refund_bank_holder = profile.account_holder,
        refund_bank_account_no_enc = p_refund_cipher,
        refund_contact_phone = owner.phone,
        refund_details_submitted_at = v_now,
        refund_approved_by = p_actor, updated_at = v_now
    WHERE id = app.id;
  ELSE
    UPDATE kiosk_ops.kiosk_applications
    SET refund_approved_by = p_actor, updated_at = v_now WHERE id = app.id;
  END IF;
  UPDATE payment.payments SET approved_by = p_actor, updated_at = v_now
    WHERE parent_payment_id = app.payment_id AND kind = 'REFUND';
  PERFORM flow.audit(p_actor, 'KIOSK_APPLICATION_REFUND_APPROVED', 'kiosk_applications', app.id,
    jsonb_build_object('approved_by', p_actor,
      'destination_source', CASE WHEN app.seller_id IS NOT NULL OR app.bank_account_no_enc IS NULL THEN 'PERSONAL_PROFILE' ELSE 'APPLICATION' END));
END $$;
COMMIT;
