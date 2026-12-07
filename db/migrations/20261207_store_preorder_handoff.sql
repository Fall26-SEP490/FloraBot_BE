BEGIN;

INSERT INTO kiosk_ops.system_settings(key,value,description)
VALUES ('store_pickup_hours','24','Thời gian nhận hoa tại shop sau khi Seller xác nhận, giới hạn thêm bởi hạn tươi')
ON CONFLICT(key) DO NOTHING;

ALTER TABLE ordering.preorder_retrievals DROP CONSTRAINT preorder_retrievals_state_check;
ALTER TABLE ordering.preorder_retrievals
  ADD COLUMN self_actor_id uuid REFERENCES identity.users(id),
  ADD COLUMN self_session_id uuid REFERENCES kiosk_ops.slot_maintenance_sessions(id),
  ADD COLUMN store_address text,
  ADD COLUMN store_hours text,
  ADD COLUMN store_pickup_code text,
  ADD COLUMN store_pickup_before timestamptz,
  ADD COLUMN store_ready_at timestamptz,
  ADD COLUMN collected_at timestamptz,
  ADD COLUMN review_reason text;
ALTER TABLE ordering.web_requests DROP CONSTRAINT web_requests_state_check;
ALTER TABLE ordering.web_requests ADD CONSTRAINT web_requests_state_check
  CHECK (state IN ('REQUESTED','QUOTED','ORDERED','REJECTED','CANCELLED','RETRIEVAL_PENDING','STORE_PICKUP_READY','STORE_PICKUP_REVIEW'));

-- Older records only prove removal from the locker. Require a shop check before sending the new instructions.
UPDATE ordering.web_requests w SET state='RETRIEVAL_PENDING', updated_at=public.app_now()
FROM ordering.preorder_retrievals r
WHERE w.id=r.request_id AND r.state='RETRIEVED_TO_SHOP' AND w.state='STORE_PICKUP_READY';
UPDATE ordering.preorder_retrievals
SET state='REMOVED_FROM_KIOSK',ready_email_queued_at=NULL,ready_email_sent_at=NULL
WHERE state='RETRIEVED_TO_SHOP';
ALTER TABLE ordering.preorder_retrievals ADD CONSTRAINT preorder_retrievals_state_check
  CHECK (state IN ('PENDING_ASSIGNMENT','ASSIGNED','SELF_ASSIGNED','REMOVED_FROM_KIOSK','STORE_READY','COLLECTED','NEEDS_REVIEW'));

CREATE OR REPLACE FUNCTION flow.complete_preorder_retrieval(
  p_task uuid,p_kiosk uuid,p_slot uuid,p_actor uuid,p_bouquet uuid,p_reason text
) RETURNS boolean LANGUAGE plpgsql AS $$
DECLARE r ordering.preorder_retrievals; b kiosk_ops.bouquets;
BEGIN
  SELECT r0.* INTO r FROM ordering.preorder_retrievals r0
  WHERE r0.kiosk_id=p_kiosk AND r0.slot_id=p_slot AND r0.bouquet_id=p_bouquet
    AND ((r0.state='SELF_ASSIGNED' AND r0.self_actor_id=p_actor AND r0.self_session_id=p_task)
      OR (r0.state='ASSIGNED' AND r0.task_id=p_task AND EXISTS (
        SELECT 1 FROM kiosk_ops.staff_tasks t JOIN kiosk_ops.staff_inventory_tasks i ON i.task_id=t.id
        WHERE t.id=r0.task_id AND t.assignee_id=p_actor AND t.status='IN_PROGRESS'
          AND i.action='REMOVE' AND i.expected_bouquet_id=p_bouquet)))
  FOR UPDATE;

  IF NOT FOUND THEN RETURN false; END IF;
  SELECT * INTO b FROM kiosk_ops.bouquets WHERE id=p_bouquet FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Bouquet missing' USING ERRCODE='P0002'; END IF;

  UPDATE kiosk_ops.bouquets SET status=CASE WHEN b.status='DAMAGED' THEN 'DAMAGED' ELSE 'RETURNED' END
  WHERE id=p_bouquet;
  INSERT INTO kiosk_ops.inventory_logs(bouquet_id,slot_id,movement_type,performed_by,reason)
  VALUES(p_bouquet,p_slot,'RETURN_SELLER',p_actor,btrim(p_reason));
  PERFORM flow.release_slot_empty(p_slot);
  UPDATE ordering.preorder_retrievals SET state='REMOVED_FROM_KIOSK',retrieved_at=public.app_now()
  WHERE request_id=r.request_id;
  PERFORM flow.audit(p_actor,'PREORDER_REMOVED_FROM_KIOSK','web_requests',r.request_id,
    jsonb_build_object('sessionId',p_task,'slotId',p_slot));
  RETURN true;
END $$;

CREATE FUNCTION flow.update_preorder_store_pickup(
  p_request uuid,p_actor uuid,p_action text,p_address text,p_hours text,p_code text,p_reason text
) RETURNS uuid LANGUAGE plpgsql AS $$
DECLARE
  w ordering.web_requests; o ordering.orders; r ordering.preorder_retrievals; b kiosk_ops.bouquets;
  v_now timestamptz:=public.app_now(); v_deadline timestamptz;
BEGIN
  SELECT * INTO w FROM ordering.web_requests WHERE id=p_request FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Không tìm thấy đơn thu hồi' USING ERRCODE='P0002'; END IF;
  PERFORM 1 FROM identity.users
  WHERE id=p_actor AND role='SELLER' AND seller_id=w.seller_id AND status='ACTIVE' FOR SHARE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Yêu cầu Seller của shop' USING ERRCODE='42501'; END IF;

  SELECT * INTO o FROM ordering.orders WHERE id=w.order_id FOR UPDATE;
  SELECT * INTO r FROM ordering.preorder_retrievals WHERE request_id=p_request AND order_id=o.id FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Không tìm thấy yêu cầu thu hồi' USING ERRCODE='P0002'; END IF;

  IF (p_action='COLLECT' AND r.state='COLLECTED' AND o.completed_at IS NOT NULL)
      OR (p_action='REFUND' AND r.state='NEEDS_REVIEW' AND o.status IN ('DISPENSE_FAILED','REFUNDED')) THEN
    RETURN o.id;
  END IF;
  IF o.status NOT IN ('PAID','DISPENSING') OR w.state NOT IN ('RETRIEVAL_PENDING','STORE_PICKUP_READY','STORE_PICKUP_REVIEW')
      OR EXISTS (SELECT 1 FROM payment.payments WHERE order_id=o.id AND kind='REFUND' AND status IN ('PENDING','SUCCEEDED')) THEN
    RAISE EXCEPTION 'Đơn không còn đủ điều kiện giao tại shop' USING ERRCODE='22023';
  END IF;

  IF p_action='READY' THEN
    IF r.state='STORE_READY' THEN RETURN o.id; END IF;
    IF r.state<>'REMOVED_FROM_KIOSK' OR coalesce(length(btrim(p_address)),0) NOT BETWEEN 5 AND 500
        OR coalesce(length(btrim(p_hours)),0) NOT BETWEEN 2 AND 200 THEN
      RAISE EXCEPTION 'Cần xác nhận hoa đã về shop, địa chỉ và giờ nhận' USING ERRCODE='22023';
    END IF;
    SELECT * INTO b FROM kiosk_ops.bouquets WHERE id=r.bouquet_id FOR UPDATE;
    v_deadline:=least(v_now+flow.cfg_hour('store_pickup_hours'),b.sellable_until);
    IF b.status IS DISTINCT FROM 'RETURNED' OR v_deadline<=v_now THEN
      RAISE EXCEPTION 'Bó hoa đã quá hạn hoặc không đủ điều kiện giao. Hãy báo hoa không đạt.' USING ERRCODE='22023';
    END IF;
    UPDATE ordering.preorder_retrievals
    SET state='STORE_READY',store_ready_at=v_now,store_address=btrim(p_address),store_hours=btrim(p_hours),
        store_pickup_before=v_deadline,store_pickup_code=upper(encode(gen_random_bytes(6),'hex'))
    WHERE request_id=p_request;
    UPDATE ordering.web_requests SET state='STORE_PICKUP_READY',updated_at=v_now WHERE id=p_request;
  ELSIF p_action='COLLECT' THEN
    IF r.state<>'STORE_READY' OR r.store_pickup_before<=v_now
        OR r.store_pickup_code IS DISTINCT FROM upper(btrim(p_code)) THEN
      RAISE EXCEPTION 'Mã nhận tại shop sai hoặc đã hết hạn' USING ERRCODE='22023';
    END IF;
    UPDATE kiosk_ops.bouquets SET status='PICKED_UP'
    WHERE id=r.bouquet_id AND status='RETURNED' AND sellable_until>v_now;
    IF NOT FOUND THEN RAISE EXCEPTION 'Bó hoa không còn đủ điều kiện giao' USING ERRCODE='22023'; END IF;
    IF o.status='PAID' THEN
      PERFORM flow.set_order_status(o.id,'DISPENSING','USER',p_actor,'Xác minh mã nhận tại cửa hàng');
    END IF;
    PERFORM flow.complete_order(o.id,'USER','Đã giao hoa tại cửa hàng');
    UPDATE ordering.preorder_retrievals SET state='COLLECTED',collected_at=v_now,store_pickup_code=NULL
    WHERE request_id=p_request;
    UPDATE ordering.web_requests SET state='ORDERED',updated_at=v_now WHERE id=p_request;
  ELSIF p_action='ISSUE' THEN
    IF r.state='NEEDS_REVIEW' THEN RETURN o.id; END IF;
    IF r.state NOT IN ('REMOVED_FROM_KIOSK','STORE_READY') OR coalesce(length(btrim(p_reason)),0) NOT BETWEEN 5 AND 500 THEN
      RAISE EXCEPTION 'Cần nêu lý do hoa không đủ điều kiện giao' USING ERRCODE='22023';
    END IF;
    UPDATE ordering.preorder_retrievals SET state='NEEDS_REVIEW',review_reason=btrim(p_reason),store_pickup_code=NULL
    WHERE request_id=p_request;
    UPDATE ordering.web_requests SET state='STORE_PICKUP_REVIEW',updated_at=v_now WHERE id=p_request;
  ELSIF p_action='REFUND' THEN
    IF r.state<>'NEEDS_REVIEW' THEN
      RAISE EXCEPTION 'Chỉ yêu cầu hoàn tiền cho đơn đang cần xử lý' USING ERRCODE='22023';
    END IF;
    PERFORM flow.dispense_failed(o.id, 'Đơn nhận tại shop: '||r.review_reason);
    UPDATE ordering.web_requests SET state='ORDERED',updated_at=v_now WHERE id=p_request;
  ELSE
    RAISE EXCEPTION 'Thao tác không hợp lệ' USING ERRCODE='22023';
  END IF;
  PERFORM flow.audit(p_actor,'PREORDER_STORE_'||p_action,'web_requests',p_request,jsonb_build_object('orderId',o.id));
  RETURN o.id;
END $$;

CREATE FUNCTION flow.expire_store_pickups() RETURNS int LANGUAGE plpgsql AS $$
DECLARE r record; n int:=0;
BEGIN
  FOR r IN SELECT p.request_id FROM ordering.preorder_retrievals p
    JOIN ordering.web_requests w ON w.id=p.request_id
    WHERE p.state='STORE_READY' AND w.state='STORE_PICKUP_READY' AND p.store_pickup_before<=public.app_now()
    ORDER BY w.id FOR UPDATE OF w,p SKIP LOCKED
  LOOP
    UPDATE ordering.preorder_retrievals
    SET state='NEEDS_REVIEW',review_reason='Khách quá hạn nhận tại cửa hàng',store_pickup_code=NULL
    WHERE request_id=r.request_id;
    UPDATE ordering.web_requests SET state='STORE_PICKUP_REVIEW',updated_at=public.app_now() WHERE id=r.request_id;
    PERFORM flow.audit(NULL,'PREORDER_STORE_PICKUP_EXPIRED','web_requests',r.request_id,'{}','SYSTEM');
    n:=n+1;
  END LOOP;
  RETURN n;
END $$;

COMMIT;
