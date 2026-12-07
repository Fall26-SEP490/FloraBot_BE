BEGIN;

-- The deployed project has one active Admin. Keep the approval and payout
-- evidence steps, but allow that same Admin to perform both steps.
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
  PERFORM flow.require_active_admin(p_actor);
  SELECT * INTO app FROM kiosk_ops.kiosk_applications WHERE id = p_app_id FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Đơn đăng ký % không tồn tại', p_app_id; END IF;
  IF app.status <> 'REFUND_PENDING' THEN
    RAISE EXCEPTION 'Đơn đăng ký không ở trạng thái chờ hoàn tiền (hiện tại: %)', app.status USING ERRCODE = 'P0001';
  END IF;
  IF app.refund_approved_by IS NULL THEN
    RAISE EXCEPTION 'Khoản hoàn cần được quản trị viên duyệt trước khi chi' USING ERRCODE = 'P0001';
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

COMMIT;
