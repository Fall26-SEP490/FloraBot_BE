-- Seller-owned lifecycle for seller-funded flower-order refunds.
-- Sellers create the refund, access the customer's order-scoped destination,
-- transfer externally, and finalize with their transfer reference and evidence.
BEGIN;

CREATE OR REPLACE FUNCTION flow.seller_create_direct_refund(
    p_order uuid,
    p_seller uuid,
    p_actor uuid,
    p_amount bigint,
    p_reason text
)
RETURNS uuid
LANGUAGE plpgsql
AS $$
DECLARE
    v_order ordering.orders;
    v_charge payment.payments;
    v_refund_id uuid;
    v_refunded bigint;
    v_reason text := btrim(coalesce(p_reason, ''));
BEGIN
    PERFORM flow.check_seller_user(p_actor, p_seller);

    IF NOT EXISTS (
        SELECT 1 FROM identity.users
        WHERE id = p_actor AND role = 'SELLER' AND seller_id = p_seller AND status = 'ACTIVE'
    ) THEN
        RAISE EXCEPTION 'Tài khoản không phải chủ shop đang hoạt động';
    END IF;

    IF p_amount IS NULL OR p_amount <= 0 THEN
        RAISE EXCEPTION 'Số tiền hoàn phải lớn hơn 0';
    END IF;
    IF length(v_reason) < 5 OR length(v_reason) > 500 OR v_reason ~ '[[:cntrl:]]' THEN
        RAISE EXCEPTION 'Lý do hoàn phải có 5–500 ký tự hợp lệ';
    END IF;

    SELECT * INTO v_order
    FROM ordering.orders
    WHERE id = p_order AND seller_id = p_seller
    FOR UPDATE;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'Đơn hàng không tồn tại hoặc không thuộc shop này';
    END IF;
    IF v_order.status <> 'COMPLETED' THEN
        RAISE EXCEPTION 'Seller chỉ được tạo hoàn tiền cho đơn đã hoàn tất';
    END IF;

    SELECT * INTO v_charge
    FROM payment.payments
    WHERE checkout_id = v_order.checkout_id
      AND kind = 'CHARGE'
      AND status = 'SUCCEEDED'
    FOR UPDATE;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'Đơn chưa có khoản thu thành công';
    END IF;
    IF v_charge.funding_provenance <> 'SELLER_DIRECT' AND NOT coalesce(v_charge.is_direct_receipt, false) THEN
        RAISE EXCEPTION 'Chỉ khoản thu trực tiếp của shop mới được seller hoàn';
    END IF;
    IF v_charge.seller_id IS DISTINCT FROM p_seller THEN
        RAISE EXCEPTION 'Khoản thu không được ghim cho shop này';
    END IF;

    SELECT coalesce(sum(amount), 0) INTO v_refunded
    FROM payment.payments
    WHERE order_id = v_order.id AND kind = 'REFUND' AND status IN ('PENDING', 'SUCCEEDED');
    IF v_refunded + p_amount > v_charge.amount THEN
        RAISE EXCEPTION 'Tổng tiền hoàn vượt số tiền khách đã thanh toán';
    END IF;

    -- approved_by is required by the existing refund row contract. For this
    -- flow it records the seller actor who owns and initiated the refund.
    v_refund_id := flow.create_refund(v_order.id, p_amount, v_reason, p_actor, 'MANUAL');
    PERFORM flow.audit(p_actor, 'SELLER_DIRECT_REFUND_CREATED', 'payments', v_refund_id,
        jsonb_build_object('order_id', v_order.id, 'seller_id', p_seller, 'amount', p_amount));
    RETURN v_refund_id;
END;
$$;

CREATE OR REPLACE FUNCTION flow.seller_confirm_direct_refund(
    p_refund uuid,
    p_seller uuid,
    p_actor uuid
)
RETURNS void
LANGUAGE plpgsql
AS $$
DECLARE
    v_refund payment.payments;
    v_order ordering.orders;
    v_transfer payment.seller_refund_transfers;
    v_now timestamptz := public.app_now();
    v_refunded bigint;
BEGIN
    PERFORM flow.check_seller_user(p_actor, p_seller);
    IF NOT EXISTS (
        SELECT 1 FROM identity.users
        WHERE id = p_actor AND role = 'SELLER' AND seller_id = p_seller AND status = 'ACTIVE'
    ) THEN
        RAISE EXCEPTION 'Tài khoản không phải chủ shop đang hoạt động';
    END IF;

    SELECT * INTO v_refund
    FROM payment.payments
    WHERE id = p_refund AND kind = 'REFUND'
    FOR UPDATE;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'Khoản hoàn không tồn tại';
    END IF;
    IF v_refund.status <> 'PENDING' THEN
        RAISE EXCEPTION 'Khoản hoàn không còn chờ xử lý';
    END IF;
    IF v_refund.funding_provenance <> 'SELLER_DIRECT' AND NOT coalesce(v_refund.is_direct_receipt, false) THEN
        RAISE EXCEPTION 'Khoản hoàn không thuộc luồng seller hoàn trực tiếp';
    END IF;

    SELECT * INTO v_order
    FROM ordering.orders
    WHERE id = v_refund.order_id AND seller_id = p_seller
    FOR UPDATE;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'Khoản hoàn không thuộc shop này';
    END IF;

    SELECT * INTO v_transfer
    FROM payment.seller_refund_transfers
    WHERE refund_id = p_refund
      AND seller_id = p_seller
      AND submitted_by = p_actor
      AND status = 'PENDING_REVIEW'
    FOR UPDATE;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'Chưa có xác nhận chuyển khoản của seller đang chờ chốt';
    END IF;

    UPDATE payment.seller_refund_transfers
    SET status = 'CONFIRMED', reviewed_by = p_actor, reviewed_at = v_now, updated_at = v_now
    WHERE id = v_transfer.id;

    UPDATE payment.payments
    SET status = 'SUCCEEDED', paid_at = v_now, paid_by = p_actor,
        gateway_txn_id = coalesce(gateway_txn_id, v_transfer.provider_reference,
            gateway || '-RF-' || replace(id::text, '-', '')),
        updated_at = v_now
    WHERE id = p_refund;

    -- Seller-direct refunds settle outside FloraBot and must not create a
    -- platform payout or seller-wallet ledger entry.
    SELECT coalesce(sum(amount), 0) INTO v_refunded
    FROM payment.payments
    WHERE order_id = v_order.id AND kind = 'REFUND' AND status = 'SUCCEEDED';

    IF v_order.status = 'DISPUTED' AND NOT EXISTS (
        SELECT 1 FROM payment.payments
        WHERE order_id = v_order.id AND kind = 'REFUND' AND status = 'PENDING'
    ) THEN
        PERFORM flow.set_order_status(v_order.id,
            CASE WHEN v_refunded >= v_order.total_amount THEN 'REFUNDED' ELSE 'COMPLETED' END,
            'SELLER', p_actor, 'Seller xác nhận đã hoàn trực tiếp ' || v_refund.amount || 'đ');
        PERFORM flow.move_pending_to_available(v_order.id, 'Đối soát sau khiếu nại seller');
    ELSIF v_order.status = 'COMPLETED' AND v_refunded >= v_order.total_amount THEN
        PERFORM flow.set_order_status(v_order.id, 'REFUNDED', 'SELLER', p_actor,
            'Seller xác nhận đã hoàn trực tiếp toàn bộ đơn');
    ELSIF v_order.status = 'DISPENSE_FAILED' AND v_refunded >= v_order.total_amount THEN
        PERFORM flow.set_order_status(v_order.id, 'REFUNDED', 'SELLER', p_actor,
            'Seller xác nhận đã hoàn trực tiếp do tủ không nhả hàng');
    END IF;

    PERFORM flow.audit(p_actor, 'SELLER_DIRECT_REFUND_CONFIRMED', 'payments', p_refund,
        jsonb_build_object('amount', v_refund.amount, 'order_id', v_order.id,
            'seller_id', p_seller, 'reference', v_transfer.provider_reference));

    IF NOT EXISTS (
        SELECT 1 FROM payment.payments
        WHERE order_id = v_order.id AND kind = 'REFUND' AND status = 'PENDING'
    ) THEN
        UPDATE ordering.orders
        SET refund_bank_name = NULL, refund_bank_account_enc = NULL, refund_bank_holder = NULL
        WHERE id = v_order.id AND refund_bank_name IS NOT NULL;
        IF FOUND THEN
            PERFORM flow.audit(NULL, 'REFUND_INFO_CLEARED', 'orders', v_order.id);
        END IF;
    END IF;
END;
$$;

COMMIT;
