-- Transfer refund decisions and payout access to Operations Managers.
-- Existing active Admin approvals remain valid for in-flight refunds.
-- Order payouts retain their distinct approver/payer rule; kiosk payouts retain
-- the existing single-actor confirmation rule.
BEGIN;

CREATE OR REPLACE FUNCTION flow.admin_refund(p_order uuid, p_admin uuid, p_amount bigint, p_reason text) RETURNS uuid LANGUAGE plpgsql AS $$
DECLARE o ordering.orders;
BEGIN
  PERFORM flow.require_operations_manager(p_admin);
  SELECT * INTO o FROM ordering.orders WHERE id = p_order FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Đơn % không tồn tại', p_order; END IF;
  IF o.status <> 'COMPLETED' THEN RAISE EXCEPTION 'Hoàn thủ công chỉ áp dụng cho đơn đã hoàn tất'; END IF;
  PERFORM flow.audit(p_admin, 'ADMIN_REFUND', 'orders', o.id, jsonb_build_object('amount', p_amount, 'reason', p_reason));
  RETURN flow.create_refund(o.id, p_amount, p_reason, p_admin, 'MANUAL');
END $$;

CREATE OR REPLACE FUNCTION flow.approve_refund(p_refund uuid, p_admin uuid) RETURNS void LANGUAGE plpgsql AS $$
DECLARE r payment.payments;
BEGIN
  PERFORM flow.require_operations_manager(p_admin);
  SELECT * INTO r FROM payment.payments WHERE id=p_refund AND kind='REFUND' FOR UPDATE;
  IF NOT FOUND OR r.status<>'PENDING' THEN RAISE EXCEPTION 'Lệnh hoàn không ở trạng thái chờ'; END IF;
  IF r.approved_by=p_admin THEN RETURN; END IF;
  IF EXISTS(SELECT 1 FROM identity.users WHERE id=r.approved_by AND role IN ('ADMIN','OPERATIONS_MANAGER')) THEN
    RAISE EXCEPTION 'Lệnh hoàn đã có người duyệt, không được thay người duyệt';
  END IF;
  UPDATE payment.payments SET approved_by=p_admin WHERE id=p_refund;
  PERFORM flow.audit(p_admin,'REFUND_APPROVED','payments',p_refund,jsonb_build_object('amount',r.amount));
END $$;

CREATE OR REPLACE FUNCTION flow.confirm_refund(
    p_refund uuid,
    p_admin uuid,
    p_proof_url text,
    p_now timestamptz DEFAULT NULL
)
RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    v_now timestamptz := flow.tick(p_now);
    r payment.payments;
    o ordering.orders;
    j uuid := public.uuid_v7();
    v_refunded bigint;
    v_sub payment.seller_refund_transfers;
BEGIN
    PERFORM flow.require_operations_manager(p_admin);

    SELECT * INTO r FROM payment.payments WHERE id = p_refund AND kind = 'REFUND' FOR UPDATE;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'Lệnh hoàn % không tồn tại', p_refund;
    END IF;

    IF r.status <> 'PENDING' THEN
        RAISE EXCEPTION 'Lệnh hoàn không ở trạng thái chờ (%)', r.status;
    END IF;

    -- Human admin approval check: must be approved by an active refund approver
    IF NOT EXISTS (
        SELECT 1 FROM identity.users
        WHERE id = r.approved_by AND role IN ('ADMIN','OPERATIONS_MANAGER') AND status = 'ACTIVE'
    ) THEN
        RAISE EXCEPTION 'Lệnh hoàn cần quản lý vận hành duyệt trước khi chi';
    END IF;

    -- Platform-funded payouts still require two distinct reviewers.
    IF r.approved_by = p_admin
        AND (r.funding_provenance = 'SELLER_DIRECT' OR coalesce(r.is_direct_receipt, false)) IS NOT TRUE THEN
        RAISE EXCEPTION 'Người chi phải khác người duyệt';
    END IF;

    SELECT * INTO o FROM ordering.orders WHERE id = r.order_id FOR UPDATE;

    -- =========================================================================
    -- BRANCH A: SELLER DIRECT MANUAL REFUND
    -- =========================================================================
    IF r.funding_provenance = 'SELLER_DIRECT' OR coalesce(r.is_direct_receipt, false) THEN
        SELECT * INTO v_sub FROM payment.seller_refund_transfers WHERE refund_id = r.id FOR UPDATE;
        IF NOT FOUND OR v_sub.status <> 'PENDING_REVIEW' THEN
            RAISE EXCEPTION 'Lệnh hoàn tiền trực tiếp của người bán (%) chưa có chuyển khoản hợp lệ chờ duyệt', r.id;
        END IF;

        -- Reviewer independence: manager confirming transfer cannot be the submitter
        IF v_sub.submitted_by = p_admin THEN
            RAISE EXCEPTION 'Quản trị viên duyệt xác nhận phải khác người bán gửi chuyển khoản';
        END IF;

        -- Attach admin confirmation proof if provided
        IF p_proof_url IS NOT NULL AND btrim(p_proof_url) <> '' THEN
            PERFORM flow.attach('payment', 'refund', r.id, p_proof_url, 'PROOF', p_admin);
        END IF;

        -- Mark transfer confirmed
        UPDATE payment.seller_refund_transfers
        SET status = 'CONFIRMED',
            reviewed_by = p_admin,
            reviewed_at = v_now,
            updated_at = v_now
        WHERE id = v_sub.id;

        -- Mark refund payment succeeded with provider reference
        UPDATE payment.payments
        SET status = 'SUCCEEDED',
            paid_at = v_now,
            paid_by = p_admin,
            gateway_txn_id = coalesce(gateway_txn_id, v_sub.provider_reference, r.gateway || '-RF-' || replace(r.id::text, '-', ''))
        WHERE id = r.id;

        -- DIRECT REFUND: ZERO platform cash / SELLER_PENDING / SELLER_AVAILABLE ledger entries!

        -- Update order status
        SELECT coalesce(sum(amount), 0) INTO v_refunded
        FROM payment.payments
        WHERE order_id = o.id AND kind = 'REFUND' AND status = 'SUCCEEDED';

        IF o.status = 'DISPUTED' AND NOT EXISTS (
            SELECT 1 FROM payment.payments WHERE order_id = o.id AND kind = 'REFUND' AND status = 'PENDING'
        ) THEN
            PERFORM flow.set_order_status(o.id, CASE WHEN v_refunded >= o.total_amount THEN 'REFUNDED' ELSE 'COMPLETED' END, 'ADMIN', p_admin, 'Người bán đã hoàn trực tiếp ' || r.amount || 'đ');
            PERFORM flow.move_pending_to_available(o.id, 'Đối soát sau khiếu nại');
        ELSIF o.status = 'COMPLETED' AND v_refunded >= o.total_amount THEN
            PERFORM flow.set_order_status(o.id, 'REFUNDED', 'ADMIN', p_admin, 'Người bán đã hoàn trực tiếp 100%');
        ELSIF o.status = 'DISPENSE_FAILED' AND v_refunded >= o.total_amount THEN
            PERFORM flow.set_order_status(o.id, 'REFUNDED', 'ADMIN', p_admin, 'Người bán đã hoàn trực tiếp 100% do tủ không nhả hàng');
        END IF;

        PERFORM flow.audit(p_admin, 'SELLER_DIRECT_REFUND_CONFIRMED', 'payments', r.id,
            jsonb_build_object('amount', r.amount, 'order', o.order_code, 'seller_id', o.seller_id, 'reference', v_sub.provider_reference));

        -- Clear customer bank account if all refunds finalized
        IF o.id IS NOT NULL AND NOT EXISTS (
            SELECT 1 FROM payment.payments WHERE order_id = o.id AND kind = 'REFUND' AND status = 'PENDING'
        ) THEN
            UPDATE ordering.orders
            SET refund_bank_name = NULL, refund_bank_account_enc = NULL, refund_bank_holder = NULL
            WHERE id = o.id AND refund_bank_name IS NOT NULL;
            IF FOUND THEN PERFORM flow.audit(NULL, 'REFUND_INFO_CLEARED', 'orders', o.id); END IF;
        END IF;

        RETURN;
    END IF;

    -- =========================================================================
    -- BRANCH B: LEGACY PLATFORM REFUND (Preserved byte-for-byte behavior)
    -- =========================================================================
    IF r.purpose = 'ORDER_CHECKOUT' AND o.refund_bank_name IS NULL THEN
        RAISE EXCEPTION 'Đơn % chưa có tài khoản nhận hoàn: khách khai trên e-receipt (submit_refund_info) rồi quản lý vận hành mới chuyển khoản được', o.order_code;
    END IF;

    IF p_proof_url IS NULL OR btrim(p_proof_url) = '' THEN
        RAISE EXCEPTION 'Chi hoàn phải kèm chứng từ chuyển khoản';
    END IF;

    PERFORM pg_advisory_xact_lock(hashtext('seller:' || coalesce(o.seller_id::text, 'none')));
    PERFORM flow.attach('payment', 'refund', r.id, p_proof_url, 'PROOF', p_admin);

    UPDATE payment.payments
    SET status = 'SUCCEEDED',
        paid_at = v_now,
        paid_by = p_admin,
        gateway_txn_id = coalesce(gateway_txn_id, r.gateway || '-RF-' || replace(r.id::text, '-', ''))
    WHERE id = r.id;

    IF EXISTS (
        SELECT 1 FROM payment.ledger_entries
        WHERE ref_type = 'REFUND' AND ref_id = r.id AND account = 'REFUND_CLEARING'
    ) THEN
        INSERT INTO payment.ledger_entries (journal_id, account, seller_id, amount, ref_type, ref_id, memo) VALUES
            (j, 'REFUND_CLEARING',  NULL,  r.amount, 'REFUND_PAYOUT', r.id, 'Đã chi hoàn cho khách'),
            (j, 'GATEWAY_CLEARING', NULL, -r.amount, 'REFUND_PAYOUT', r.id, 'Chi hoàn qua ' || r.gateway);
    ELSE
        PERFORM flow.refund_allocation(r.id, 'GATEWAY_CLEARING');
    END IF;

    SELECT coalesce(sum(amount), 0) INTO v_refunded
    FROM payment.payments
    WHERE order_id = o.id AND kind = 'REFUND' AND status = 'SUCCEEDED';

    IF o.status = 'DISPUTED' AND NOT EXISTS (
        SELECT 1 FROM payment.payments WHERE order_id = o.id AND kind = 'REFUND' AND status = 'PENDING'
    ) THEN
        PERFORM flow.set_order_status(o.id, CASE WHEN v_refunded >= o.total_amount THEN 'REFUNDED' ELSE 'COMPLETED' END, 'ADMIN', p_admin, 'Đã chi hoàn ' || r.amount || 'đ');
        PERFORM flow.move_pending_to_available(o.id, 'Đối soát sau khiếu nại');
    ELSIF o.status = 'COMPLETED' AND v_refunded >= o.total_amount THEN
        PERFORM flow.set_order_status(o.id, 'REFUNDED', 'ADMIN', p_admin, 'Đã chi hoàn 100% sau đối soát');
    ELSIF o.status = 'DISPENSE_FAILED' AND v_refunded >= o.total_amount THEN
        PERFORM flow.set_order_status(o.id, 'REFUNDED', 'ADMIN', p_admin, 'Đã chi hoàn 100% do tủ không nhả hàng');
    END IF;

    PERFORM flow.audit(p_admin, 'REFUND_CONFIRMED', 'payments', r.id, jsonb_build_object('amount', r.amount, 'order', o.order_code));

    IF o.id IS NOT NULL AND NOT EXISTS (
        SELECT 1 FROM payment.payments WHERE order_id = o.id AND kind = 'REFUND' AND status = 'PENDING'
    ) THEN
        UPDATE ordering.orders
        SET refund_bank_name = NULL, refund_bank_account_enc = NULL, refund_bank_holder = NULL
        WHERE id = o.id AND refund_bank_name IS NOT NULL;
        IF FOUND THEN PERFORM flow.audit(NULL, 'REFUND_INFO_CLEARED', 'orders', o.id); END IF;
    END IF;
END $$;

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

CREATE OR REPLACE FUNCTION flow.kiosk_application_refund_confirm(
  p_app_id uuid, p_actor uuid, p_reference text, p_attachment_id uuid,
  p_now timestamptz DEFAULT NULL
) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
  v_now timestamptz := flow.tick(p_now);
  app kiosk_ops.kiosk_applications;
  p payment.payments;
  j uuid := public.uuid_v7();
BEGIN
  PERFORM flow.require_operations_manager(p_actor);
  SELECT * INTO app FROM kiosk_ops.kiosk_applications WHERE id = p_app_id FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Đơn đăng ký % không tồn tại', p_app_id; END IF;
  IF app.status <> 'REFUND_PENDING' THEN
    RAISE EXCEPTION 'Đơn đăng ký không ở trạng thái chờ hoàn tiền (hiện tại: %)', app.status USING ERRCODE = 'P0001';
  END IF;
  IF app.refund_approved_by IS NULL THEN
    RAISE EXCEPTION 'Khoản hoàn cần được quản lý vận hành duyệt trước khi chi' USING ERRCODE = 'P0001';
  END IF;
  IF p_reference IS NULL OR length(btrim(p_reference)) < 3 THEN
    RAISE EXCEPTION 'Mã giao dịch chuyển khoản không hợp lệ' USING ERRCODE = '22023';
  END IF;
  IF p_attachment_id IS NULL OR NOT EXISTS (
    SELECT 1 FROM notify.attachments
    WHERE id = p_attachment_id AND owner_service = 'kiosk_ops'
      AND owner_type = 'kiosk_application' AND owner_id = app.id AND phase = 'PROOF'
  ) THEN
    RAISE EXCEPTION 'Cần đính kèm chứng từ chuyển khoản hợp lệ' USING ERRCODE = 'P0001';
  END IF;

  SELECT * INTO p FROM payment.payments
  WHERE parent_payment_id = app.payment_id AND kind = 'REFUND' FOR UPDATE;
  IF p.id IS NOT NULL THEN
    UPDATE payment.payments
    SET status = 'SUCCEEDED', paid_at = v_now, gateway_txn_id = btrim(p_reference), updated_at = v_now
    WHERE id = p.id;
    INSERT INTO payment.ledger_entries (journal_id, account, seller_id, amount, ref_type, ref_id, memo) VALUES
      (j, 'REFUND_CLEARING', NULL, p.amount, 'REFUND_PAYOUT', p.id, 'Đã chi tiền hoàn đơn đăng ký kiosk'),
      (j, 'GATEWAY_CLEARING', NULL, -p.amount, 'REFUND_PAYOUT', p.id, 'Chi tiền qua tài khoản ngân hàng');
  END IF;

  UPDATE kiosk_ops.kiosk_applications
  SET status = 'REFUNDED', refund_paid_by = p_actor, refund_reference = btrim(p_reference), updated_at = v_now
  WHERE id = app.id;
  PERFORM flow.audit(p_actor, 'KIOSK_APPLICATION_REFUND_CONFIRMED', 'kiosk_applications', app.id,
                     jsonb_build_object('reference', btrim(p_reference), 'proof', p_attachment_id));
END $$;

CREATE OR REPLACE FUNCTION payment.v2_rf_list_seller_refunds(
    p_seller_id uuid,
    p_status_filter text,
    p_offset integer,
    p_limit integer
)
RETURNS TABLE (
    id uuid,
    order_id uuid,
    order_code text,
    amount bigint,
    status text,
    submission_status text,
    reason text,
    created_at timestamptz,
    is_approved boolean,
    transferred_at timestamptz
)
LANGUAGE plpgsql
STABLE
AS $$
BEGIN
    RETURN QUERY
    SELECT p.id,
           p.order_id,
           o.order_code,
           p.amount,
           p.status,
           st.status AS submission_status,
           p.reason,
           p.created_at,
           (p.approved_by IS NOT NULL AND EXISTS(
               SELECT 1 FROM identity.users u WHERE u.id = p.approved_by AND u.role IN ('ADMIN','OPERATIONS_MANAGER') AND u.status = 'ACTIVE'
           )) AS is_approved,
           st.transferred_at
    FROM payment.payments p
    JOIN ordering.orders o ON o.id = p.order_id
    LEFT JOIN payment.seller_refund_transfers st ON st.refund_id = p.id
    WHERE p.kind = 'REFUND'
      AND o.seller_id = p_seller_id
      AND (p.funding_provenance = 'SELLER_DIRECT' OR coalesce(p.is_direct_receipt, false) = true)
      AND (p_status_filter IS NULL OR p.status = p_status_filter)
    ORDER BY p.created_at DESC, p.id DESC
    OFFSET p_offset LIMIT p_limit;
END;
$$;

CREATE OR REPLACE FUNCTION payment.v2_rf_get_seller_refund_detail(
    p_seller_id uuid,
    p_refund_id uuid
)
RETURNS TABLE (
    id uuid,
    order_id uuid,
    order_code text,
    amount bigint,
    status text,
    reason text,
    created_at timestamptz,
    is_approved boolean,
    has_bank boolean,
    sub_id uuid,
    provider_reference text,
    transferred_at timestamptz,
    sub_status text,
    sub_note text,
    sub_created timestamptz,
    reviewed_by uuid,
    reviewed_at timestamptz
)
LANGUAGE plpgsql
STABLE
AS $$
BEGIN
    RETURN QUERY
    SELECT p.id,
           p.order_id,
           o.order_code,
           p.amount,
           p.status,
           p.reason,
           p.created_at,
           (p.approved_by IS NOT NULL AND EXISTS(
               SELECT 1 FROM identity.users u WHERE u.id = p.approved_by AND u.role IN ('ADMIN','OPERATIONS_MANAGER') AND u.status = 'ACTIVE'
           )) AS is_approved,
           o.refund_bank_name IS NOT NULL AS has_bank,
           st.id AS sub_id,
           st.provider_reference,
           st.transferred_at,
           st.status AS sub_status,
           st.note AS sub_note,
           st.created_at AS sub_created,
           st.reviewed_by,
           st.reviewed_at
    FROM payment.payments p
    JOIN ordering.orders o ON o.id = p.order_id
    LEFT JOIN payment.seller_refund_transfers st ON st.refund_id = p.id
    WHERE p.id = p_refund_id
      AND p.kind = 'REFUND'
      AND o.seller_id = p_seller_id
      AND (p.funding_provenance = 'SELLER_DIRECT' OR coalesce(p.is_direct_receipt, false) = true);
END;
$$;

CREATE OR REPLACE FUNCTION payment.v2_rf_lock_refund_for_bank_details(
    p_seller_id uuid,
    p_refund_id uuid
)
RETURNS TABLE (
    id uuid,
    order_id uuid,
    status text,
    is_approved boolean,
    refund_bank_name text,
    refund_bank_holder text,
    refund_bank_account_enc text
)
LANGUAGE plpgsql
VOLATILE
AS $$
BEGIN
    RETURN QUERY
    SELECT p.id,
           p.order_id,
           p.status,
           (p.approved_by IS NOT NULL AND EXISTS(
               SELECT 1 FROM identity.users u WHERE u.id = p.approved_by AND u.role IN ('ADMIN','OPERATIONS_MANAGER') AND u.status = 'ACTIVE'
           )) AS is_approved,
           o.refund_bank_name,
           o.refund_bank_holder,
           o.refund_bank_account_enc
    FROM payment.payments p
    JOIN ordering.orders o ON o.id = p.order_id
    WHERE p.id = p_refund_id
      AND p.kind = 'REFUND'
      AND o.seller_id = p_seller_id
      AND (p.funding_provenance = 'SELLER_DIRECT' OR coalesce(p.is_direct_receipt, false) = true)
    FOR UPDATE OF p, o;
END;
$$;

CREATE OR REPLACE FUNCTION payment.v2_rf_check_evidence_upload_eligibility(
    p_seller_id uuid,
    p_refund_id uuid
)
RETURNS TABLE (
    status text,
    is_approved boolean
)
LANGUAGE plpgsql
STABLE
AS $$
BEGIN
    RETURN QUERY
    SELECT p.status,
           (p.approved_by IS NOT NULL AND EXISTS(
               SELECT 1 FROM identity.users u WHERE u.id = p.approved_by AND u.role IN ('ADMIN','OPERATIONS_MANAGER') AND u.status = 'ACTIVE'
           )) AS is_approved
    FROM payment.payments p
    JOIN ordering.orders o ON o.id = p.order_id
    WHERE p.id = p_refund_id
      AND p.kind = 'REFUND'
      AND o.seller_id = p_seller_id
      AND (p.funding_provenance = 'SELLER_DIRECT' OR coalesce(p.is_direct_receipt, false) = true);
END;
$$;

CREATE OR REPLACE FUNCTION payment.v2_rf_lock_refund_for_submit_transfer(
    p_seller_id uuid,
    p_refund_id uuid
)
RETURNS TABLE (
    id uuid,
    order_id uuid,
    amount bigint,
    status text,
    is_approved boolean,
    refund_bank_name text,
    refund_bank_holder text,
    refund_bank_account_enc text
)
LANGUAGE plpgsql
VOLATILE
AS $$
BEGIN
    RETURN QUERY
    SELECT p.id,
           p.order_id,
           p.amount,
           p.status,
           (p.approved_by IS NOT NULL AND EXISTS(
               SELECT 1 FROM identity.users u WHERE u.id = p.approved_by AND u.role IN ('ADMIN','OPERATIONS_MANAGER') AND u.status = 'ACTIVE'
           )) AS is_approved,
           o.refund_bank_name,
           o.refund_bank_holder,
           o.refund_bank_account_enc
    FROM payment.payments p
    JOIN ordering.orders o ON o.id = p.order_id
    WHERE p.id = p_refund_id
      AND p.kind = 'REFUND'
      AND o.seller_id = p_seller_id
      AND (p.funding_provenance = 'SELLER_DIRECT' OR coalesce(p.is_direct_receipt, false) = true)
    FOR UPDATE OF p, o;
END;
$$;

COMMIT;
