BEGIN;

-- A custom preorder that the customer simply does not collect is not a
-- delivery failure. Keep the paid order, release the customer hold and let
-- the shop retrieve the bouquet safely for collection at the shop.
INSERT INTO kiosk_ops.system_settings(key,value,description)
VALUES ('web_pickup_hours','24','Thoi gian khach nhan hoa dat truoc sau khi shop nap hoa (gio)')
ON CONFLICT(key) DO UPDATE SET value=excluded.value, description=excluded.description;

ALTER TABLE ordering.web_requests DROP CONSTRAINT IF EXISTS web_requests_state_check;
ALTER TABLE ordering.web_requests ADD CONSTRAINT web_requests_state_check
  CHECK (state IN ('REQUESTED','QUOTED','ORDERED','REJECTED','CANCELLED','RETRIEVAL_PENDING','STORE_PICKUP_READY'));
ALTER TABLE ordering.web_requests ADD COLUMN IF NOT EXISTS pickup_reminder_queued_at timestamptz;
ALTER TABLE ordering.web_requests ADD COLUMN IF NOT EXISTS pickup_reminder_sent_at timestamptz;

CREATE TABLE IF NOT EXISTS ordering.preorder_retrievals (
  request_id uuid PRIMARY KEY REFERENCES ordering.web_requests(id) ON DELETE CASCADE,
  order_id uuid NOT NULL UNIQUE REFERENCES ordering.orders(id),
  kiosk_id uuid NOT NULL REFERENCES kiosk_ops.kiosks(id),
  slot_id uuid NOT NULL REFERENCES kiosk_ops.slots(id),
  bouquet_id uuid NOT NULL REFERENCES kiosk_ops.bouquets(id),
  seller_id uuid NOT NULL REFERENCES identity.sellers(id),
  task_id uuid UNIQUE REFERENCES kiosk_ops.staff_tasks(id),
  state text NOT NULL CHECK (state IN ('PENDING_ASSIGNMENT','ASSIGNED','RETRIEVED_TO_SHOP')),
  reminder_queued_at timestamptz,
  reminder_sent_at timestamptz,
  ready_email_queued_at timestamptz,
  ready_email_sent_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT public.app_now(),
  retrieved_at timestamptz
);
CREATE INDEX IF NOT EXISTS preorder_retrievals_seller_state_idx
  ON ordering.preorder_retrievals(seller_id,state,created_at DESC);

-- Apply the new window to orders that have not been loaded. A loaded order
-- keeps its existing window, which was validated against the bouquet's shelf
-- life when the shop loaded it. This also covers holds on faulted slots.
UPDATE ordering.web_requests r
SET pickup_before = r.pickup_at + interval '24 hours', updated_at = public.app_now()
FROM ordering.orders o
WHERE o.id=r.order_id AND r.kind='CUSTOM' AND r.state='ORDERED'
  AND o.status IN ('PAID','DISPENSING') AND r.pickup_before>public.app_now()
  AND NOT EXISTS (
    SELECT 1 FROM kiosk_ops.slots s WHERE s.hold_order_id=o.id
  );

-- Loading is the contractual start of the customer's collection window.
CREATE OR REPLACE FUNCTION flow.web_fulfill(p_id uuid, p_seller uuid, p_actor uuid, p_slot uuid, p_qr text)
RETURNS uuid LANGUAGE plpgsql AS $$
DECLARE w ordering.web_requests; o ordering.orders; s kiosk_ops.slots; pr catalog.flower_products;
  v_seller_status text; b uuid; v_now timestamptz:=public.app_now(); v_deadline timestamptz:=v_now+interval '24 hours';
BEGIN
  SELECT * INTO w FROM ordering.web_requests WHERE id=p_id AND seller_id=p_seller FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Khong co quyen xu ly yeu cau'; END IF;
  PERFORM flow.check_seller_user(p_actor,p_seller);
  SELECT * INTO o FROM ordering.orders WHERE id=w.order_id FOR UPDATE;
  IF w.kind<>'CUSTOM' OR o.status IS DISTINCT FROM 'PAID' THEN RAISE EXCEPTION 'Chi nap don rieng da thanh toan'; END IF;
  SELECT bouquet_id INTO b FROM ordering.order_items WHERE order_id=o.id AND item_type='BOUQUET';
  IF FOUND THEN RETURN b; END IF;
  SELECT * INTO pr FROM catalog.flower_products WHERE id=w.product_id FOR KEY SHARE;
  IF NOT FOUND OR pr.status<>'ACTIVE' THEN RAISE EXCEPTION 'Mau hoa khong con duoc bat ban'; END IF;
  SELECT status INTO v_seller_status FROM identity.sellers WHERE id=p_seller;
  IF v_seller_status<>'ACTIVE' THEN RAISE EXCEPTION 'Seller dang % (goi qua han hoac bi khoa), khong nap duoc',v_seller_status; END IF;
  SELECT * INTO s FROM kiosk_ops.slots WHERE id=p_slot AND current_seller_id=p_seller AND kiosk_id=w.kiosk_id FOR UPDATE;
  IF NOT FOUND OR s.status<>'RENTED_EMPTY' OR s.zone IS DISTINCT FROM 'PREORDER' THEN RAISE EXCEPTION 'Can o PREORDER trong cua shop tai dung tu nhan'; END IF;
  IF NOT flow.slot_sellable(p_slot,p_seller) THEN RAISE EXCEPTION 'Goi cua seller da het han hoac o da bi thu hoi'; END IF;
  b:=public.uuid_v7();
  INSERT INTO kiosk_ops.bouquets(id,product_id,seller_id,qr_code,price_snapshot,status,sellable_until,stocked_at)
  VALUES(b,pr.id,p_seller,btrim(p_qr),coalesce(w.quoted_flower_price,w.quoted_price),'STOCKED',v_now+make_interval(hours=>pr.shelf_life_hours),v_now);
  UPDATE kiosk_ops.slots SET status='STOCKED',bouquet_id=b,row_version=row_version+1 WHERE id=p_slot;
  INSERT INTO kiosk_ops.inventory_logs(bouquet_id,slot_id,movement_type,batch_id,performed_by) VALUES(b,p_slot,'STOCK_IN',flow.new_batch(),p_actor);
  IF (SELECT sellable_until FROM kiosk_ops.bouquets WHERE id=b)<v_deadline THEN RAISE EXCEPTION 'Han tuoi cua hoa khong du de giu 24 gio sau khi nap'; END IF;
  UPDATE ordering.web_requests SET pickup_at=v_now,pickup_before=v_deadline,updated_at=v_now WHERE id=p_id;
  UPDATE kiosk_ops.bouquets SET status='SOLD' WHERE id=b;
  UPDATE kiosk_ops.slots SET status='HELD',hold_order_id=o.id,hold_until=v_deadline,row_version=row_version+1 WHERE id=p_slot;
  INSERT INTO ordering.order_items(order_id,item_type,bouquet_id,slot_id,name_snapshot,quantity,unit_price,line_total)
  VALUES(o.id,'BOUQUET',b,p_slot,'Hoa dat rieng: '||pr.name,1,coalesce(w.quoted_flower_price,w.quoted_price),coalesce(w.quoted_flower_price,w.quoted_price));
  UPDATE ordering.order_items SET slot_id=p_slot WHERE order_id=o.id AND item_type='ACCESSORY' AND line_status='ACTIVE';
  INSERT INTO kiosk_ops.inventory_logs(bouquet_id,slot_id,movement_type,order_id,performed_by) VALUES(b,p_slot,'SALE_OUT',o.id,p_actor);
  PERFORM flow.audit(p_actor,'WEB_ORDER_READY','orders',o.id,jsonb_build_object('request',p_id,'slot',p_slot,'pickup_before',v_deadline));
  RETURN b;
END $$;

CREATE OR REPLACE FUNCTION flow.expire_pickups(p_now timestamptz DEFAULT NULL) RETURNS int LANGUAGE plpgsql AS $$
DECLARE v_now timestamptz:=flow.tick(p_now); o record; n int:=0; v_k text; v_slot uuid; v_request uuid; v_bouquet uuid;
BEGIN
  FOR o IN SELECT od.* FROM ordering.orders od WHERE od.status IN ('PAID','DISPENSING')
      AND EXISTS(SELECT 1 FROM kiosk_ops.slots s WHERE s.hold_order_id=od.id AND s.status='HELD' AND s.hold_until<=v_now)
      AND NOT EXISTS(SELECT 1 FROM kiosk_ops.unlock_tokens t WHERE t.order_id=od.id AND t.status='OPENED')
      AND NOT EXISTS(SELECT 1 FROM kiosk_ops.mqtt_inbox i JOIN kiosk_ops.unlock_tokens t ON t.cmd_id=i.cmd_id
        WHERE t.order_id=od.id AND i.disposition='PENDING')
      ORDER BY od.id FOR UPDATE SKIP LOCKED LOOP
    SELECT r.id INTO v_request FROM ordering.web_requests r
      WHERE r.order_id=o.id AND r.kind='CUSTOM' AND r.state='ORDERED' FOR UPDATE;
    IF v_request IS NOT NULL THEN
      SELECT s.id,s.bouquet_id INTO v_slot,v_bouquet FROM kiosk_ops.slots s
        WHERE s.hold_order_id=o.id AND s.status='HELD' ORDER BY s.id LIMIT 1 FOR UPDATE;
      IF v_slot IS NOT NULL AND v_bouquet IS NOT NULL THEN
        UPDATE kiosk_ops.unlock_tokens SET status='REVOKED'
          WHERE order_id=o.id AND status IN ('ISSUED','SENT','ACKED');
        UPDATE kiosk_ops.slots SET status='PENDING_REMOVAL',hold_order_id=NULL,hold_until=NULL,row_version=row_version+1
          WHERE id=v_slot;
        UPDATE ordering.web_requests SET state='RETRIEVAL_PENDING',updated_at=v_now WHERE id=v_request;
        INSERT INTO ordering.preorder_retrievals(request_id,order_id,kiosk_id,slot_id,bouquet_id,seller_id,state)
          VALUES(v_request,o.id,o.kiosk_id,v_slot,v_bouquet,o.seller_id,'PENDING_ASSIGNMENT')
          ON CONFLICT(request_id) DO NOTHING;
        PERFORM flow.audit(NULL,'PREORDER_PICKUP_EXPIRED_RETRIEVAL_CREATED','web_requests',v_request,
          jsonb_build_object('orderId',o.id,'slotId',v_slot,'bouquetId',v_bouquet),'SYSTEM');
        n:=n+1;
      END IF;
      CONTINUE;
    END IF;
    SELECT status INTO v_k FROM kiosk_ops.kiosks WHERE id=o.kiosk_id;
    SELECT t.slot_id INTO v_slot FROM kiosk_ops.unlock_tokens t
      JOIN kiosk_ops.slots s ON s.id=t.slot_id AND s.hold_order_id=o.id
      WHERE t.order_id=o.id AND t.purpose='CUSTOMER_PICKUP'
        AND (t.status IN ('FAILED','EXPIRED') OR t.expires_at<=v_now)
      ORDER BY t.issued_at DESC,t.cmd_id DESC LIMIT 1;
    PERFORM flow.dispense_failed(o.id,CASE WHEN v_k IS DISTINCT FROM 'ONLINE'
      THEN 'Kiosk không trực tuyến trong thời gian nhận hàng'
      ELSE 'Hết thời gian giữ hàng, khách chưa nhận được hoa' END,v_slot);
    n:=n+1;
  END LOOP;
  RETURN n;
END $$;

CREATE OR REPLACE FUNCTION flow.assign_preorder_retrieval_task(
  p_id uuid,p_actor uuid,p_staff uuid,p_request uuid,p_instructions text
) RETURNS uuid LANGUAGE plpgsql AS $$
DECLARE r ordering.preorder_retrievals; w ordering.web_requests; existing kiosk_ops.staff_tasks;
BEGIN
  SELECT * INTO r FROM ordering.preorder_retrievals WHERE request_id=p_request FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Yeu cau thu hoi khong ton tai' USING ERRCODE='P0002'; END IF;
  SELECT * INTO w FROM ordering.web_requests WHERE id=p_request AND seller_id=r.seller_id FOR SHARE;
  IF NOT FOUND OR r.state<>'PENDING_ASSIGNMENT' THEN RAISE EXCEPTION 'Yeu cau thu hoi khong con cho phan cong' USING ERRCODE='22023'; END IF;
  PERFORM 1 FROM identity.users WHERE id=p_actor AND role='SELLER' AND seller_id=r.seller_id AND status='ACTIVE';
  IF NOT FOUND THEN RAISE EXCEPTION 'Seller active required' USING ERRCODE='42501'; END IF;
  PERFORM 1 FROM identity.users WHERE id=p_staff AND role='SELLER_STAFF' AND seller_id=r.seller_id AND status='ACTIVE';
  IF NOT FOUND THEN RAISE EXCEPTION 'Nhan vien shop khong hop le' USING ERRCODE='22023'; END IF;
  IF p_id IS NULL OR length(btrim(p_instructions)) NOT BETWEEN 10 AND 500 THEN RAISE EXCEPTION 'Thong tin giao viec khong hop le' USING ERRCODE='22023'; END IF;
  PERFORM pg_advisory_xact_lock(hashtextextended('preorder-retrieval:'||p_request::text,0));
  SELECT * INTO existing FROM kiosk_ops.staff_tasks WHERE id=p_id FOR SHARE;
  IF FOUND THEN
    IF existing.assigned_by=p_actor AND existing.assignee_id=p_staff AND existing.seller_id=r.seller_id
       AND EXISTS(SELECT 1 FROM ordering.preorder_retrievals x WHERE x.request_id=p_request AND x.task_id=p_id) THEN RETURN p_id; END IF;
    RAISE EXCEPTION 'Task ID already used' USING ERRCODE='40001';
  END IF;
  PERFORM flow.assign_staff_task(p_id,p_actor,p_staff,'DELIVERY',r.kiosk_id,r.seller_id,NULL,p_instructions);
  INSERT INTO kiosk_ops.staff_inventory_tasks(task_id,slot_id,action,expected_bouquet_id,product_id)
    VALUES(p_id,r.slot_id,'REMOVE',r.bouquet_id,NULL);
  UPDATE ordering.preorder_retrievals SET task_id=p_id,state='ASSIGNED' WHERE request_id=p_request;
  PERFORM flow.audit(p_actor,'PREORDER_RETRIEVAL_ASSIGNED','web_requests',p_request,jsonb_build_object('taskId',p_id,'assigneeId',p_staff));
  RETURN p_id;
END $$;

CREATE OR REPLACE FUNCTION flow.complete_preorder_retrieval(
  p_task uuid,p_kiosk uuid,p_slot uuid,p_actor uuid,p_bouquet uuid,p_reason text
) RETURNS boolean LANGUAGE plpgsql AS $$
DECLARE r ordering.preorder_retrievals; b kiosk_ops.bouquets;
BEGIN
  SELECT r.* INTO r FROM ordering.preorder_retrievals r
    JOIN kiosk_ops.staff_tasks t ON t.id=r.task_id
    JOIN kiosk_ops.staff_inventory_tasks i ON i.task_id=t.id
    WHERE r.task_id=p_task AND r.kiosk_id=p_kiosk AND r.slot_id=p_slot AND r.bouquet_id=p_bouquet
      AND r.state='ASSIGNED' AND t.assignee_id=p_actor AND t.status='IN_PROGRESS'
      AND i.action='REMOVE' AND i.expected_bouquet_id=p_bouquet FOR UPDATE;
  IF NOT FOUND THEN RETURN false; END IF;
  SELECT * INTO b FROM kiosk_ops.bouquets WHERE id=p_bouquet FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Bouquet missing' USING ERRCODE='P0002'; END IF;
  UPDATE kiosk_ops.bouquets SET status=CASE WHEN b.status='DAMAGED' THEN 'DAMAGED' ELSE 'RETURNED' END WHERE id=p_bouquet;
  INSERT INTO kiosk_ops.inventory_logs(bouquet_id,slot_id,movement_type,performed_by,reason)
    VALUES(p_bouquet,p_slot,'RETURN_SELLER',p_actor,btrim(p_reason));
  PERFORM flow.release_slot_empty(p_slot);
  UPDATE ordering.preorder_retrievals SET state='RETRIEVED_TO_SHOP',retrieved_at=public.app_now() WHERE request_id=r.request_id;
  UPDATE ordering.web_requests SET state='STORE_PICKUP_READY',updated_at=public.app_now() WHERE id=r.request_id;
  PERFORM flow.audit(p_actor,'PREORDER_RETRIEVED_TO_SHOP','web_requests',r.request_id,jsonb_build_object('taskId',p_task,'slotId',p_slot));
  RETURN true;
END $$;

COMMIT;
