BEGIN;

-- The physical repair workflow must not wait for a manual bank transfer.
-- A DISPENSE_FAILED incident can be technically resolved while its refund remains
-- PENDING; payment.confirm_refund remains the only operation that marks the
-- customer's refund as paid.
CREATE OR REPLACE FUNCTION flow.resolve_device_fault(
  p_dispute uuid, p_admin uuid, p_note text, p_now timestamptz DEFAULT NULL
) RETURNS void LANGUAGE plpgsql AS $$
DECLARE v_now timestamptz := flow.tick(p_now); d ordering.disputes; s kiosk_ops.slots; v_bstatus text;
BEGIN
  SELECT * INTO d FROM ordering.disputes
    WHERE id=p_dispute AND kind IN ('DEVICE_FAULT','DISPENSE_FAILED') FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Sự cố % không tồn tại', p_dispute; END IF;
  IF d.status <> 'OPEN' THEN RAISE EXCEPTION 'Sự cố đã đóng (%)', d.status; END IF;

  IF d.slot_id IS NOT NULL THEN
    SELECT * INTO s FROM kiosk_ops.slots WHERE id=d.slot_id FOR UPDATE;
    IF s.status='FAULT' THEN
      IF s.bouquet_id IS NULL THEN
        PERFORM flow.release_slot_empty(s.id);
      ELSE
        SELECT status INTO v_bstatus FROM kiosk_ops.bouquets WHERE id=s.bouquet_id;
        UPDATE kiosk_ops.slots
          SET status=CASE WHEN v_bstatus<>'STOCKED' THEN 'PENDING_REMOVAL'
                          WHEN flow.slot_sellable(id,current_seller_id) THEN 'STOCKED'
                          ELSE 'PENDING_RELEASE' END,
              hold_until=NULL, hold_order_id=NULL, row_version=row_version+1
          WHERE id=s.id;
      END IF;
    END IF;
  END IF;

  UPDATE ordering.disputes
    SET status='RESOLVED_FIXED', decision=p_note, decided_by=p_admin, resolved_at=v_now
    WHERE id=d.id;
  PERFORM flow.audit(p_admin,'DEVICE_FAULT_RESOLVED','disputes',d.id,
    jsonb_build_object('note',p_note,'refundPending',EXISTS(
      SELECT 1 FROM payment.payments WHERE order_id=d.order_id AND kind='REFUND' AND status='PENDING')));
END $$;

COMMIT;
