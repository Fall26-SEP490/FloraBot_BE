-- Seller-direct flower refunds are owned by the seller self-service API.
-- Keep manager refund flows for platform-funded payments and other existing uses.
BEGIN;

-- No API or SQL caller remains for the old manager-only submission reader.
DROP FUNCTION IF EXISTS payment.v2_rf_get_admin_seller_submission(uuid);

CREATE OR REPLACE FUNCTION flow.admin_refund(
    p_order uuid,
    p_admin uuid,
    p_amount bigint,
    p_reason text
)
RETURNS uuid
LANGUAGE plpgsql
AS $$
DECLARE
    v_order ordering.orders;
BEGIN
    PERFORM flow.require_operations_manager(p_admin);

    SELECT * INTO v_order
    FROM ordering.orders
    WHERE id = p_order
    FOR UPDATE;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'Đơn % không tồn tại', p_order;
    END IF;
    IF v_order.status <> 'COMPLETED' THEN
        RAISE EXCEPTION 'Hoàn thủ công chỉ áp dụng cho đơn đã hoàn tất';
    END IF;
    IF EXISTS (
        SELECT 1 FROM payment.payments charge
        WHERE charge.checkout_id = v_order.checkout_id
          AND charge.kind = 'CHARGE'
          AND charge.status = 'SUCCEEDED'
          AND (charge.funding_provenance = 'SELLER_DIRECT' OR coalesce(charge.is_direct_receipt, false))
    ) THEN
        RAISE EXCEPTION 'Khoản thanh toán trực tiếp của shop phải được seller xử lý hoàn tiền';
    END IF;

    PERFORM flow.audit(p_admin, 'ADMIN_REFUND', 'orders', v_order.id,
        jsonb_build_object('amount', p_amount, 'reason', p_reason));
    RETURN flow.create_refund(v_order.id, p_amount, p_reason, p_admin, 'MANUAL');
END;
$$;

CREATE OR REPLACE FUNCTION flow.approve_refund(p_refund uuid, p_admin uuid)
RETURNS void
LANGUAGE plpgsql
AS $$
DECLARE
    v_refund payment.payments;
BEGIN
    PERFORM flow.require_operations_manager(p_admin);
    SELECT * INTO v_refund
    FROM payment.payments
    WHERE id = p_refund AND kind = 'REFUND'
    FOR UPDATE;
    IF NOT FOUND OR v_refund.status <> 'PENDING' THEN
        RAISE EXCEPTION 'Lệnh hoàn không ở trạng thái chờ';
    END IF;
    IF v_refund.funding_provenance = 'SELLER_DIRECT' OR coalesce(v_refund.is_direct_receipt, false) THEN
        RAISE EXCEPTION 'Khoản hoàn thanh toán trực tiếp do seller xử lý';
    END IF;
    IF v_refund.approved_by = p_admin THEN
        RETURN;
    END IF;
    IF EXISTS (
        SELECT 1 FROM identity.users
        WHERE id = v_refund.approved_by AND role IN ('ADMIN', 'OPERATIONS_MANAGER')
    ) THEN
        RAISE EXCEPTION 'Lệnh hoàn đã có người duyệt, không được thay người duyệt';
    END IF;
    UPDATE payment.payments SET approved_by = p_admin WHERE id = p_refund;
    PERFORM flow.audit(p_admin, 'REFUND_APPROVED', 'payments', p_refund,
        jsonb_build_object('amount', v_refund.amount));
END;
$$;

-- Any direct refund settlement must be performed by its active owning seller.
-- This also closes the legacy manager confirm_refund path without changing the
-- manager settlement behavior for platform-funded refunds.
CREATE OR REPLACE FUNCTION flow.require_seller_owned_direct_refund_payout()
RETURNS trigger
LANGUAGE plpgsql
AS $$
DECLARE
    v_seller_id uuid;
BEGIN
    IF NEW.kind <> 'REFUND'
       OR NEW.status <> 'SUCCEEDED'
       OR (NEW.funding_provenance IS DISTINCT FROM 'SELLER_DIRECT' AND NOT coalesce(NEW.is_direct_receipt, false)) THEN
        RETURN NEW;
    END IF;

    SELECT o.seller_id INTO v_seller_id
    FROM ordering.orders o
    WHERE o.id = NEW.order_id;
    IF v_seller_id IS NULL OR NOT EXISTS (
        SELECT 1 FROM identity.users u
        WHERE u.id = NEW.paid_by
          AND u.role = 'SELLER'
          AND u.seller_id = v_seller_id
          AND u.status = 'ACTIVE'
    ) THEN
        RAISE EXCEPTION 'Khoản hoàn thanh toán trực tiếp chỉ được chốt bởi seller sở hữu shop';
    END IF;
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS payments_seller_direct_refund_payout_insert_guard ON payment.payments;
CREATE TRIGGER payments_seller_direct_refund_payout_insert_guard
BEFORE INSERT ON payment.payments
FOR EACH ROW
EXECUTE FUNCTION flow.require_seller_owned_direct_refund_payout();

DROP TRIGGER IF EXISTS payments_seller_direct_refund_payout_update_guard ON payment.payments;
CREATE TRIGGER payments_seller_direct_refund_payout_update_guard
BEFORE UPDATE OF kind, status, paid_by, funding_provenance, is_direct_receipt
ON payment.payments
FOR EACH ROW
EXECUTE FUNCTION flow.require_seller_owned_direct_refund_payout();

COMMIT;
