-- Run only against an isolated, migrated verification database with seed data.
-- psql -v ON_ERROR_STOP=1 -f tests/sql/walkin-pickup-window.sql
-- No provider calls or hardware dispatch; all fixtures are rolled back.
BEGIN;
DO $$
DECLARE k uuid:=public.uuid_v7(); sl uuid:=public.uuid_v7(); b uuid:=public.uuid_v7();
  o uuid:=public.uuid_v7(); co uuid:=public.uuid_v7(); seller uuid; product uuid;
  first_cmd uuid; next_cmd uuid; c uuid; old_hold timestamptz; pending uuid:=public.uuid_v7(); n int;
BEGIN
  SELECT id,seller_id INTO product,seller FROM catalog.flower_products LIMIT 1;
  INSERT INTO kiosk_ops.kiosks(id,code,name,address,region,hardware_id,mqtt_client_id,status,last_heartbeat_at)
    VALUES(k,k::text,'Pickup rollback test','Test','Test',k::text,k::text,'ONLINE',CURRENT_TIMESTAMP);
  INSERT INTO kiosk_ops.bouquets(id,product_id,seller_id,qr_code,price_snapshot,status,stocked_at,sellable_until)
    VALUES(b,product,seller,b::text,10000,'SOLD',CURRENT_TIMESTAMP,CURRENT_TIMESTAMP+interval '1 day');
  INSERT INTO ordering.orders(id,order_code,checkout_id,seller_id,kiosk_id,status,subtotal,total_amount,tracking_token)
    VALUES(o,'TEST-'||o::text,co,seller,k,'DISPENSING',10000,10000,o::text);
  INSERT INTO kiosk_ops.slots(id,kiosk_id,slot_code,relay_channel,status,current_seller_id,bouquet_id,hold_order_id,hold_until)
    VALUES(sl,k,'S01',0,'HELD',seller,b,o,CURRENT_TIMESTAMP+interval '30 minutes');
  INSERT INTO ordering.order_items(order_id,item_type,bouquet_id,slot_id,name_snapshot,quantity,unit_price,line_total)
    VALUES(o,'BOUQUET',b,sl,'Test',1,10000,10000);
  INSERT INTO payment.payments(kind,purpose,checkout_id,gateway,idempotency_key,amount,status,paid_at)
    VALUES('CHARGE','ORDER_CHECKOUT',co,'PAYOS',co::text,10000,'SUCCEEDED',CURRENT_TIMESTAMP);
  PERFORM flow.post_order_ledger(o);
  SELECT hold_until INTO old_hold FROM kiosk_ops.slots WHERE id=sl;
  first_cmd:=flow.request_pickup(o,o::text,k);
  IF first_cmd IS NULL THEN RAISE EXCEPTION 'first command missing'; END IF;
  IF flow.request_pickup(o,o::text,k)<>first_cmd THEN RAISE EXCEPTION 'live command replaced'; END IF;
  RAISE NOTICE 'PASS live command is reused';
  IF flow.request_pickup(o,'WRONG',k) IS NOT NULL THEN RAISE EXCEPTION 'wrong receipt accepted'; END IF;
  RAISE NOTICE 'PASS wrong receipt cannot issue command';
  BEGIN
    PERFORM flow.request_pickup(o,o::text,public.uuid_v7()); RAISE EXCEPTION 'wrong kiosk accepted';
  EXCEPTION WHEN SQLSTATE 'P0001' THEN
    IF SQLERRM<>'Đơn không nhận tại kiosk này' THEN RAISE; END IF;
  END;
  RAISE NOTICE 'PASS wrong kiosk cannot issue command';
  BEGIN
    UPDATE kiosk_ops.kiosks SET last_heartbeat_at=CURRENT_TIMESTAMP-interval '1 day' WHERE id=k;
    PERFORM flow.request_pickup(o,o::text,k); RAISE EXCEPTION 'stale heartbeat accepted';
  EXCEPTION WHEN SQLSTATE 'P0001' THEN
    IF SQLERRM<>'Kiosk chưa có kết nối mới. Chờ tủ kết nối lại rồi thử lại.' THEN RAISE; END IF;
  END;
  RAISE NOTICE 'PASS stale heartbeat blocks opening';
  BEGIN
    PERFORM flow.release_slot_empty(sl);
    UPDATE ordering.orders SET status='COMPLETED',completed_at=CURRENT_TIMESTAMP WHERE id=o;
    PERFORM flow.request_pickup(o,o::text,k); RAISE EXCEPTION 'completed order accepted';
  EXCEPTION WHEN SQLSTATE 'P0001' THEN
    IF SQLERRM NOT LIKE 'Đơn không ở trạng thái chờ nhận%' THEN RAISE; END IF;
  END;
  RAISE NOTICE 'PASS completed order cannot reopen';
  UPDATE kiosk_ops.unlock_tokens SET status='FAILED' WHERE cmd_id=first_cmd;
  BEGIN
    PERFORM flow.request_pickup(o,o::text,k); RAISE EXCEPTION 'active failed command replaced';
  EXCEPTION WHEN SQLSTATE '22023' THEN NULL; END;
  RAISE NOTICE 'PASS failed command cannot overlap its signed TTL';
  UPDATE kiosk_ops.unlock_tokens SET issued_at=CURRENT_TIMESTAMP-interval '2 minutes',expires_at=CURRENT_TIMESTAMP-interval '1 second' WHERE cmd_id=first_cmd;
  INSERT INTO kiosk_ops.mqtt_inbox(event_id,kiosk_id,cmd_id,event,payload_hash,occurred_at)
    VALUES(pending,k,first_cmd,'OPENED',repeat('a',64),CURRENT_TIMESTAMP);
  BEGIN
    PERFORM flow.request_pickup(o,o::text,k); RAISE EXCEPTION 'pending sensor ignored';
  EXCEPTION WHEN SQLSTATE '22023' THEN NULL; END;
  RAISE NOTICE 'PASS pending sensor evidence blocks replacement';
  UPDATE kiosk_ops.mqtt_inbox SET disposition='REJECTED',processed_at=CURRENT_TIMESTAMP WHERE event_id=pending;
  next_cmd:=flow.request_pickup(o,o::text,k);
  IF next_cmd=first_cmd OR next_cmd IS NULL THEN RAISE EXCEPTION 'expired command not renewed'; END IF;
  IF (SELECT hold_until FROM kiosk_ops.slots WHERE id=sl)<>old_hold THEN RAISE EXCEPTION 'hold deadline extended'; END IF;
  IF EXISTS(SELECT 1 FROM payment.payments WHERE order_id=o AND kind='REFUND') THEN RAISE EXCEPTION 'early refund'; END IF;
  RAISE NOTICE 'PASS renewal keeps original hold and creates no refund';
  FOR n IN 1..2 LOOP
    UPDATE kiosk_ops.unlock_tokens SET issued_at=CURRENT_TIMESTAMP-interval '2 minutes',expires_at=CURRENT_TIMESTAMP-interval '1 second' WHERE cmd_id=next_cmd;
    c:=flow.request_pickup(o,o::text,k);
    IF c IS NULL OR c=next_cmd THEN RAISE EXCEPTION 'repeat renewal failed'; END IF;
    next_cmd:=c;
  END LOOP;
  IF (SELECT count(*) FROM kiosk_ops.unlock_tokens WHERE order_id=o AND status IN ('ISSUED','SENT','ACKED'))<>1 THEN RAISE EXCEPTION 'multiple live commands'; END IF;
  RAISE NOTICE 'PASS repeated renewal leaves exactly one live command';
  BEGIN
    UPDATE kiosk_ops.unlock_tokens SET status='SENT' WHERE cmd_id=next_cmd;
    UPDATE kiosk_ops.unlock_tokens SET status='ACKED' WHERE cmd_id=next_cmd;
    UPDATE kiosk_ops.unlock_tokens SET status='OPENED',door_opened_at=CURRENT_TIMESTAMP WHERE cmd_id=next_cmd;
    PERFORM flow.request_pickup(o,o::text,k); RAISE EXCEPTION 'open door accepted';
  EXCEPTION WHEN SQLSTATE '22023' THEN NULL; END;
  RAISE NOTICE 'PASS open door blocks another command';
  UPDATE kiosk_ops.unlock_tokens SET status='EXPIRED',door_opened_at=NULL,
    issued_at=CURRENT_TIMESTAMP-interval '2 minutes',expires_at=CURRENT_TIMESTAMP-interval '1 second' WHERE cmd_id=next_cmd;
  UPDATE kiosk_ops.slots SET hold_until=CURRENT_TIMESTAMP+interval '10 seconds' WHERE id=sl;
  next_cmd:=flow.request_pickup(o,o::text,k);
  IF (SELECT expires_at FROM kiosk_ops.unlock_tokens WHERE cmd_id=next_cmd)>(SELECT hold_until FROM kiosk_ops.slots WHERE id=sl) THEN RAISE EXCEPTION 'command extends beyond hold'; END IF;
  RAISE NOTICE 'PASS last command is bounded by pickup deadline';
  UPDATE kiosk_ops.slots SET hold_until=CURRENT_TIMESTAMP-interval '1 second' WHERE id=sl;
  BEGIN
    PERFORM flow.request_pickup(o,o::text,k); RAISE EXCEPTION 'expired hold accepted';
  EXCEPTION WHEN SQLSTATE 'P0001' THEN
    IF SQLERRM<>'Hết thời gian giữ hàng tại tủ' THEN RAISE; END IF;
  END;
  RAISE NOTICE 'PASS expired hold denies pickup';
  UPDATE kiosk_ops.mqtt_inbox SET disposition='PENDING',processed_at=NULL WHERE event_id=pending;
  PERFORM flow.expire_pickups();
  IF (SELECT status FROM ordering.orders WHERE id=o)<>'DISPENSING' THEN RAISE EXCEPTION 'refund raced pending door event'; END IF;
  RAISE NOTICE 'PASS refund waits for pending door evidence';
  UPDATE kiosk_ops.mqtt_inbox SET disposition='REJECTED',processed_at=CURRENT_TIMESTAMP WHERE event_id=pending;
  -- Original refund flow must be idempotent across repeated expiry sweeps.
  PERFORM flow.expire_pickups(); PERFORM flow.expire_pickups();
  IF (SELECT status FROM ordering.orders WHERE id=o)<>'DISPENSE_FAILED' THEN RAISE EXCEPTION 'order not failed at pickup deadline'; END IF;
  IF (SELECT count(*) FROM ordering.disputes WHERE order_id=o AND kind='DISPENSE_FAILED')<>1 THEN RAISE EXCEPTION 'incident not unique'; END IF;
  IF (SELECT count(*) FROM payment.payments WHERE order_id=o AND kind='REFUND')<>1 THEN RAISE EXCEPTION 'refund not unique'; END IF;
  RAISE NOTICE 'PASS pickup deadline creates one incident and one refund';
END $$;

ROLLBACK;
