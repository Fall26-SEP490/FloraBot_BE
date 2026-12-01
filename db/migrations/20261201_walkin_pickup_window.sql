BEGIN;

-- A command's TTL is not the customer's pickup deadline. Preserve a live
-- command on repeated calls; mint a replacement only after the old signed
-- command can no longer actuate and after durable device evidence is drained.
CREATE OR REPLACE FUNCTION flow.request_pickup(p_order uuid, p_tracking text, p_kiosk uuid, p_now timestamptz DEFAULT NULL)
RETURNS uuid LANGUAGE plpgsql AS $$
DECLARE v_now timestamptz := flow.tick(p_now); o ordering.orders; v_cmd uuid; v_first uuid; s record;
BEGIN
  SELECT * INTO o FROM ordering.orders WHERE id=p_order FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Đơn % không tồn tại',p_order; END IF;
  IF o.kiosk_id<>p_kiosk THEN RAISE EXCEPTION 'Đơn không nhận tại kiosk này'; END IF;
  IF coalesce(p_tracking,'')='' OR o.tracking_token<>p_tracking THEN
    PERFORM flow.audit(p_kiosk,'PICKUP_CODE_REJECTED','orders',o.id,NULL,'KIOSK');
    RETURN NULL;
  END IF;
  IF EXISTS(SELECT 1 FROM ordering.web_requests WHERE order_id=o.id) THEN
    RAISE EXCEPTION 'Đơn đặt trước phải nhận bằng OTP email tại kiosk.' USING ERRCODE='22023';
  END IF;
  IF o.status NOT IN ('PAID','DISPENSING') THEN RAISE EXCEPTION 'Đơn không ở trạng thái chờ nhận (%)',o.status; END IF;
  IF NOT EXISTS(SELECT 1 FROM kiosk_ops.kiosks WHERE id=p_kiosk AND status='ONLINE'
      AND last_heartbeat_at>v_now-make_interval(secs=>flow.cfg('heartbeat_offline_seconds'))) THEN
    RAISE EXCEPTION 'Kiosk chưa có kết nối mới. Chờ tủ kết nối lại rồi thử lại.';
  END IF;
  -- NOWAIT avoids an order -> token / token -> order deadlock with sensor processing.
  PERFORM 1 FROM kiosk_ops.slots WHERE hold_order_id=o.id ORDER BY id FOR UPDATE NOWAIT;
  PERFORM 1 FROM kiosk_ops.unlock_tokens WHERE order_id=o.id ORDER BY id FOR UPDATE NOWAIT;
  IF NOT EXISTS(SELECT 1 FROM kiosk_ops.slots WHERE hold_order_id=o.id AND status='HELD' AND hold_until>v_now)
      OR EXISTS(SELECT 1 FROM kiosk_ops.slots WHERE hold_order_id=o.id AND hold_until<=v_now) THEN
    RAISE EXCEPTION 'Hết thời gian giữ hàng tại tủ';
  END IF;
  IF EXISTS(SELECT 1 FROM kiosk_ops.unlock_tokens WHERE order_id=o.id
      AND (status='OPENED' OR (door_opened_at IS NOT NULL AND door_closed_at IS NULL))) THEN
    RAISE EXCEPTION 'Cửa đang mở. Nhận hoa và đóng cửa trước khi thao tác tiếp.' USING ERRCODE='22023';
  END IF;
  IF EXISTS(SELECT 1 FROM kiosk_ops.mqtt_inbox i JOIN kiosk_ops.unlock_tokens t ON t.cmd_id=i.cmd_id
      WHERE t.order_id=o.id AND i.disposition='PENDING') THEN
    RAISE EXCEPTION 'Tủ đang xử lý phản hồi cửa. Chờ cập nhật rồi thử lại.' USING ERRCODE='22023';
  END IF;
  SELECT t.cmd_id INTO v_cmd FROM kiosk_ops.unlock_tokens t
    JOIN kiosk_ops.slots slot ON slot.id=t.slot_id AND slot.kiosk_id=t.kiosk_id
    WHERE t.order_id=o.id AND t.kiosk_id=p_kiosk AND t.purpose='CUSTOMER_PICKUP'
      AND t.status IN ('ISSUED','SENT','ACKED') AND t.expires_at>v_now
      AND slot.hold_order_id=o.id AND slot.status='HELD'
    ORDER BY t.issued_at,t.cmd_id LIMIT 1;
  IF v_cmd IS NOT NULL THEN RETURN v_cmd; END IF;
  -- Even a FAILED command might already be in transit: wait for its signed TTL.
  IF EXISTS(SELECT 1 FROM kiosk_ops.unlock_tokens t JOIN kiosk_ops.slots slot ON slot.id=t.slot_id
      WHERE t.order_id=o.id AND slot.hold_order_id=o.id AND t.expires_at>v_now) THEN
    RAISE EXCEPTION 'Lệnh trước chưa hết hiệu lực. Chờ hết lệnh rồi thử mở lại.' USING ERRCODE='22023';
  END IF;
  IF EXISTS(SELECT 1 FROM kiosk_ops.manual_unlock_retries r JOIN kiosk_ops.unlock_tokens t ON t.cmd_id=r.parent_cmd_id
      WHERE t.order_id=o.id AND r.state IN ('PENDING','PUBLISHED') AND r.expires_at>extract(epoch FROM v_now)) THEN
    RAISE EXCEPTION 'Tủ đang xử lý phản hồi cửa. Chờ cập nhật rồi thử lại.' USING ERRCODE='22023';
  END IF;
  UPDATE kiosk_ops.unlock_tokens SET status='EXPIRED'
    WHERE order_id=o.id AND status IN ('ISSUED','SENT','ACKED') AND expires_at<=v_now;
  FOR s IN SELECT id,kiosk_id,hold_until FROM kiosk_ops.slots
      WHERE hold_order_id=o.id AND status='HELD' AND hold_until>v_now ORDER BY id LOOP
    INSERT INTO kiosk_ops.unlock_tokens(kiosk_id,slot_id,purpose,order_id,token_hash,issued_at,expires_at)
    VALUES(s.kiosk_id,s.id,'CUSTOMER_PICKUP',o.id,
      encode(sha256(convert_to(public.uuid_v7()::text,'UTF8')),'hex'),v_now,
      least(v_now+flow.cfg_min('token_minutes'),s.hold_until)) RETURNING cmd_id INTO v_cmd;
    v_first:=coalesce(v_first,v_cmd);
  END LOOP;
  IF o.status='PAID' THEN PERFORM flow.set_order_status(o.id,'DISPENSING','KIOSK',NULL,'Phát lệnh nhận hoa walk-in'); END IF;
  PERFORM flow.audit(p_kiosk,'PICKUP_COMMAND_REQUESTED','orders',o.id,jsonb_build_object('cmd_id',v_first),'KIOSK');
  RETURN v_first;
END $$;

-- The existing refund flow remains authoritative. Do not refund while signed
-- door evidence is still waiting to be applied or while a door is open.
CREATE OR REPLACE FUNCTION flow.expire_pickups(p_now timestamptz DEFAULT NULL) RETURNS int LANGUAGE plpgsql AS $$
DECLARE v_now timestamptz:=flow.tick(p_now); o record; n int:=0; v_k text; v_slot uuid;
BEGIN
  FOR o IN SELECT od.* FROM ordering.orders od WHERE od.status IN ('PAID','DISPENSING')
      AND EXISTS(SELECT 1 FROM kiosk_ops.slots s WHERE s.hold_order_id=od.id AND s.status='HELD' AND s.hold_until<=v_now)
      AND NOT EXISTS(SELECT 1 FROM kiosk_ops.unlock_tokens t WHERE t.order_id=od.id AND t.status='OPENED')
      AND NOT EXISTS(SELECT 1 FROM kiosk_ops.mqtt_inbox i JOIN kiosk_ops.unlock_tokens t ON t.cmd_id=i.cmd_id
        WHERE t.order_id=od.id AND i.disposition='PENDING')
      ORDER BY od.id FOR UPDATE SKIP LOCKED LOOP
    SELECT status INTO v_k FROM kiosk_ops.kiosks WHERE id=o.kiosk_id;
    SELECT t.slot_id INTO v_slot FROM kiosk_ops.unlock_tokens t
      JOIN kiosk_ops.slots s ON s.id=t.slot_id AND s.hold_order_id=o.id
      WHERE t.order_id=o.id AND t.purpose='CUSTOMER_PICKUP'
        AND NOT EXISTS(SELECT 1 FROM ordering.web_requests WHERE order_id=o.id)
        AND (t.status IN ('FAILED','EXPIRED') OR t.expires_at<=v_now)
      ORDER BY t.issued_at DESC,t.cmd_id DESC LIMIT 1;
    PERFORM flow.dispense_failed(o.id,CASE WHEN v_k IS DISTINCT FROM 'ONLINE'
      THEN 'Kiosk không trực tuyến trong thời gian nhận hàng'
      ELSE 'Hết thời gian giữ hàng, khách chưa nhận được hoa' END,v_slot);
    n:=n+1;
  END LOOP;
  RETURN n;
END $$;

CREATE OR REPLACE FUNCTION flow.device_event(p_cmd uuid, p_event text, p_now timestamptz DEFAULT NULL) RETURNS void LANGUAGE plpgsql AS $$
DECLARE v_now timestamptz := flow.tick(p_now); t kiosk_ops.unlock_tokens; v_bq uuid;
BEGIN
  IF flow.apply_quality_device_event(p_cmd,p_event,v_now) THEN RETURN; END IF;
  SELECT * INTO t FROM kiosk_ops.unlock_tokens WHERE cmd_id = p_cmd FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Lệnh % không tồn tại', p_cmd; END IF;
  -- token quá hạn: ghi EXPIRED và dừng (không RAISE để trạng thái EXPIRED được lưu)
  IF p_event IN ('SENT','ACK','OPENED') AND t.status IN ('ISSUED','SENT','ACKED') AND t.expires_at < v_now THEN
    UPDATE kiosk_ops.unlock_tokens SET status = 'EXPIRED' WHERE id = t.id;
    PERFORM flow.audit(t.kiosk_id, 'DEVICE_TOKEN_EXPIRED', 'unlock_tokens', t.id, jsonb_build_object('cmd_id', p_cmd, 'event', p_event), 'KIOSK');
    RETURN;
  END IF;
  IF p_event = 'SENT' THEN
    UPDATE kiosk_ops.unlock_tokens SET status = 'SENT', attempts = attempts + 1 WHERE id = t.id AND status IN ('ISSUED','SENT');
  ELSIF p_event = 'ACK' THEN
    UPDATE kiosk_ops.unlock_tokens SET status = 'ACKED' WHERE id = t.id AND status = 'SENT';
  ELSIF p_event = 'OPENED' THEN
    UPDATE kiosk_ops.unlock_tokens SET status = 'OPENED', door_opened_at = v_now WHERE id = t.id AND status = 'ACKED';
    IF NOT FOUND THEN RAISE EXCEPTION 'Cửa mở khi token không ở trạng thái ACKED (status %)', t.status; END IF;
  ELSIF p_event = 'CLOSED' THEN
    UPDATE kiosk_ops.unlock_tokens SET status = 'CLOSED', door_closed_at = v_now WHERE id = t.id AND status = 'OPENED';
    IF NOT FOUND THEN RAISE EXCEPTION 'Đóng cửa khi chưa mở'; END IF;
    IF t.purpose = 'CUSTOMER_PICKUP' THEN
      SELECT bouquet_id INTO v_bq FROM kiosk_ops.slots WHERE id = t.slot_id;
      UPDATE kiosk_ops.bouquets SET status = 'PICKED_UP' WHERE id = v_bq;
      PERFORM flow.release_slot_empty(t.slot_id);
      -- đơn hoàn tất khi không còn ô nào giữ cho đơn (BRD: cảm biến cửa đóng mới hoàn tất)
      IF NOT EXISTS (SELECT 1 FROM kiosk_ops.slots WHERE hold_order_id = t.order_id)
         AND (SELECT status FROM ordering.orders WHERE id = t.order_id) = 'DISPENSING' THEN
        PERFORM flow.complete_order(t.order_id, 'KIOSK', 'Cửa đã đóng, khách đã lấy hàng');
      END IF;
    END IF;
  ELSIF p_event = 'FAILED' THEN
    -- chỉ áp cho token còn sống; đủ số lần thất bại (BRD: 2) thì khóa token và DISPENSE_FAILED
    IF t.status IN ('ISSUED','SENT','ACKED') AND t.attempts >= flow.cfg('door_max_attempts') THEN
      UPDATE kiosk_ops.unlock_tokens SET status = 'FAILED' WHERE id = t.id;
      IF t.purpose = 'CUSTOMER_PICKUP' THEN
        -- A failed attempt is recoverable until the walk-in pickup deadline.
        IF NOT EXISTS(SELECT 1 FROM ordering.web_requests WHERE order_id=t.order_id)
            AND EXISTS(SELECT 1 FROM ordering.orders o JOIN kiosk_ops.slots s ON s.hold_order_id=o.id
              WHERE o.id=t.order_id AND o.status IN ('PAID','DISPENSING') AND s.id=t.slot_id
                AND s.status='HELD' AND s.hold_until>v_now) THEN
          PERFORM flow.audit(t.kiosk_id,'PICKUP_ATTEMPT_FAILED','orders',t.order_id,
            jsonb_build_object('cmd_id',p_cmd,'slot_id',t.slot_id),'KIOSK');
        ELSE
          PERFORM flow.dispense_failed(t.order_id, 'Khóa không phản hồi sau ' || t.attempts || ' lần gửi lệnh', t.slot_id);
        END IF;
      ELSE
        PERFORM flow.report_device_fault(t.kiosk_id, t.slot_id, NULL, 'Cửa kỹ thuật không mở sau ' || t.attempts || ' lần', NULL);
      END IF;
    END IF;
  ELSE RAISE EXCEPTION 'Sự kiện thiết bị lạ %', p_event; END IF;
  PERFORM flow.audit(t.kiosk_id, 'DEVICE_' || p_event, 'unlock_tokens', t.id, jsonb_build_object('cmd_id', p_cmd), 'KIOSK');
END $$;

COMMIT;
