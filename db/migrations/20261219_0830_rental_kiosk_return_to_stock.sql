-- After 20261218_1630_lease_collection_windows.sql.
-- Finalizing Manager collection returns warehouse rental kiosks to rentable stock.
BEGIN;

DO $lease_stock$
DECLARE
  body text;
  patch record;
  needle text;
  replacement text;
BEGIN
  IF to_regprocedure('flow.complete_kiosk_termination(uuid,uuid,text,uuid)') IS NULL THEN
    RAISE EXCEPTION 'flow.complete_kiosk_termination(uuid,uuid,text,uuid) is required';
  END IF;
  IF to_regprocedure('flow.confirm_return_inventory(uuid,uuid,uuid,uuid,text)') IS NULL THEN
    RAISE EXCEPTION 'Apply the lease collection migration before this migration';
  END IF;

  SELECT pg_get_functiondef('flow.complete_kiosk_termination(uuid,uuid,text,uuid)'::regprocedure)
    INTO STRICT body;
  body := replace(body, chr(13), '');

  FOR patch IN
    SELECT * FROM (VALUES
      (1, $a$IF EXISTS (
    SELECT 1 FROM kiosk_ops.slots
    WHERE kiosk_id = v_kiosk_id$a$,
       $a$PERFORM flow.confirm_return_inventory(v_kiosk_id,p_manager,p_id,p_evidence_id,p_notes);
  IF EXISTS (
    SELECT 1 FROM kiosk_ops.slots
    WHERE kiosk_id = v_kiosk_id$a$),
      (2, $a$FROM ordering.orders WHERE kiosk_id = v_kiosk_id AND status IN ('AWAITING_PAYMENT', 'PAID', 'DISPENSING')$a$,
       $a$FROM ordering.orders o WHERE o.kiosk_id = v_kiosk_id AND o.status IN ('AWAITING_PAYMENT', 'PAID', 'DISPENSING') AND NOT EXISTS(SELECT FROM ordering.preorder_retrievals rr WHERE rr.order_id=o.id AND rr.state IN ('STORE_READY','COLLECTED'))$a$),
      (3, $a$FROM ordering.web_requests WHERE kiosk_id = v_kiosk_id AND state IN ('REQUESTED', 'QUOTED', 'ORDERED')$a$,
       $a$FROM ordering.web_requests w WHERE w.kiosk_id = v_kiosk_id AND (w.state IN ('REQUESTED', 'QUOTED') OR (w.state='ORDERED' AND EXISTS (SELECT FROM ordering.orders o WHERE o.id=w.order_id AND o.status IN ('PAID','DISPENSING','AWAITING_PAYMENT'))))$a$),
      (4, $a$UPDATE kiosk_ops.kiosks SET seller_id = NULL, updated_at = v_now
  WHERE id = v_kiosk_id AND seller_id = v_seller_id;$a$,
       $a$UPDATE kiosk_ops.kiosks SET seller_id = NULL, updated_at = v_now
  WHERE id = v_kiosk_id AND seller_id = v_seller_id;
  IF EXISTS (
    SELECT 1 FROM kiosk_ops.kiosks
    WHERE id = v_kiosk_id AND rental_type_id IS NOT NULL AND seller_id IS NULL
  ) THEN
    UPDATE kiosk_ops.kiosks
    SET warehouse_state = 'STOCK', status = 'OFFLINE', updated_at = v_now
    WHERE id = v_kiosk_id AND seller_id IS NULL AND rental_type_id IS NOT NULL;

    PERFORM set_config('florabot.manager_rental_inventory_update', p_manager::text, true);
    UPDATE kiosk_ops.slots
    SET zone = 'WALK_IN', row_version = row_version + 1, updated_at = v_now
    WHERE kiosk_id = v_kiosk_id AND status = 'FREE';
    PERFORM set_config('florabot.manager_rental_inventory_update', '', true);
  END IF;$a$)
    ) AS p(step, needle, replacement)
  LOOP
    needle := replace(patch.needle, chr(13), '');
    replacement := replace(patch.replacement, chr(13), '');

    IF strpos(body, replacement) > 0 THEN
      CONTINUE;
    END IF;
    IF strpos(body, needle) = 0 THEN
      RAISE EXCEPTION 'Function complete_kiosk_termination does not match expected collection step %', patch.step;
    END IF;
    body := replace(body, needle, replacement);
  END LOOP;

  EXECUTE body;
END
$lease_stock$;

COMMIT;
