BEGIN;

-- Seller cancellation records only the reason. Keep the old SQL signature so a
-- rolling API deployment can still call it, but ignore its retired bank inputs.
CREATE OR REPLACE FUNCTION flow.kiosk_application_cancel(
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
    UPDATE kiosk_ops.kiosk_applications
    SET status = 'CANCELLED', review_note = p_reason, updated_at = v_now WHERE id = app.id;
    IF app.payment_id IS NOT NULL THEN
      UPDATE payment.payments SET status = 'CANCELLED', updated_at = v_now
      WHERE id = app.payment_id AND status = 'PENDING';
    END IF;
    PERFORM flow.audit(p_actor, 'KIOSK_APPLICATION_CANCELLED_UNPAID', 'kiosk_applications', app.id,
      jsonb_build_object('reason', p_reason));
    RETURN 'CANCELLED';
  ELSIF app.status = 'PAID_REVIEW' THEN
    IF app.seller_id IS NOT NULL THEN
      UPDATE kiosk_ops.kiosk_applications
      SET status = 'REFUND_PENDING', review_note = p_reason,
          refund_bank_name = NULL, refund_bank_holder = NULL,
          refund_bank_account_no_enc = NULL, refund_contact_phone = NULL,
          refund_details_submitted_at = NULL, updated_at = v_now
      WHERE id = app.id;
    ELSE
      UPDATE kiosk_ops.kiosk_applications
      SET status = 'REFUND_PENDING', review_note = p_reason, updated_at = v_now
      WHERE id = app.id;
    END IF;
    SELECT * INTO p FROM payment.payments WHERE id = app.payment_id;
    IF p.id IS NOT NULL THEN
      INSERT INTO payment.payments (kind, purpose, parent_payment_id, gateway, idempotency_key,
        amount, status, approved_by, reason)
      VALUES ('REFUND', 'KIOSK_APPLICATION', p.id, 'MANUAL', 'cancel-app-' || p.id,
        p.amount, 'PENDING', flow.sys_user(), coalesce(p_reason, 'SELLER_OR_CUSTOMER_VOLUNTARY_CANCEL'))
      ON CONFLICT DO NOTHING;
      INSERT INTO payment.ledger_entries (journal_id, account, seller_id, amount, ref_type, ref_id, memo) VALUES
        (j, 'PLATFORM_SUBSCRIPTION', NULL, p.amount, 'REFUND', p.id, 'Hoàn tiền hồ sơ thuê kiosk đã thanh toán'),
        (j, 'REFUND_CLEARING', NULL, -p.amount, 'REFUND', p.id, 'Phải hoàn lại theo đích hoàn được duyệt');
    END IF;
    PERFORM flow.audit(p_actor, 'KIOSK_APPLICATION_REFUND_REQUESTED', 'kiosk_applications', app.id,
      jsonb_build_object('reason', p_reason));
    RETURN 'REFUND_PENDING';
  ELSE
    RAISE EXCEPTION 'Đơn đăng ký đã được xác nhận, không thể tự hủy' USING ERRCODE = 'P0001';
  END IF;
END $$;

-- The per-application Seller destination writer is retired. Existing approved
-- snapshots are retained; Seller updates the personal profile instead.
CREATE OR REPLACE FUNCTION flow.set_kiosk_application_refund_destination(
  p_app_id uuid, p_actor uuid, p_bank_name text, p_bank_holder text,
  p_account_enc text, p_contact_phone text, p_now timestamptz DEFAULT NULL
) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
  RAISE EXCEPTION 'Cập nhật tài khoản và số điện thoại trong hồ sơ cá nhân để nhận hoàn tiền'
    USING ERRCODE = 'P0001';
END $$;

-- One approval snapshots the current personal destination atomically. The API
-- validates/decrypts the personal ciphertext and re-protects it with the
-- application refund purpose before calling this function. Compare the current
-- profile against the values read by the API to reject concurrent edits.
DROP FUNCTION IF EXISTS flow.kiosk_application_refund_approve(uuid, uuid, timestamptz);
CREATE FUNCTION flow.kiosk_application_refund_approve(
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
  PERFORM flow.require_active_admin(p_actor);
  SELECT * INTO app FROM kiosk_ops.kiosk_applications WHERE id = p_app_id FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Đơn đăng ký % không tồn tại', p_app_id; END IF;
  IF app.status <> 'REFUND_PENDING' THEN
    RAISE EXCEPTION 'Đơn đăng ký không ở trạng thái chờ hoàn tiền (hiện tại: %)', app.status USING ERRCODE = 'P0001';
  END IF;
  IF app.refund_approved_by IS NOT NULL THEN
    RAISE EXCEPTION 'Khoản hoàn đã được duyệt' USING ERRCODE = 'P0001';
  END IF;

  IF app.seller_id IS NOT NULL THEN
    SELECT * INTO owner FROM identity.users WHERE id = app.customer_id FOR SHARE;
    SELECT * INTO profile FROM identity.user_profiles WHERE user_id = app.customer_id FOR SHARE;
    IF owner.id IS NULL OR owner.role <> 'SELLER' OR owner.status <> 'ACTIVE'
       OR owner.seller_id IS DISTINCT FROM app.seller_id OR profile.user_id IS NULL
       OR nullif(btrim(profile.bank_name),'') IS NULL
       OR nullif(btrim(profile.account_holder),'') IS NULL
       OR nullif(btrim(profile.account_encrypted),'') IS NULL
       OR profile.account_last4 IS NULL
       OR owner.phone IS NULL
       OR owner.phone !~ '^(0[35789][0-9]{8}|\+84[35789][0-9]{8})$'
       OR nullif(btrim(p_refund_cipher),'') IS NULL THEN
      RAISE EXCEPTION 'Seller chưa có đủ tài khoản và số điện thoại trong hồ sơ cá nhân'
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
      'destination_source', CASE WHEN app.seller_id IS NOT NULL THEN 'PERSONAL_PROFILE' ELSE 'APPLICATION' END));
END $$;

COMMIT;
