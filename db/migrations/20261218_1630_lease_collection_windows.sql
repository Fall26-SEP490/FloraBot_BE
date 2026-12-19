-- After 20261217_incident_review.sql. No historical order or subscription rewrites.
BEGIN;
INSERT INTO kiosk_ops.system_settings(key,value,description) VALUES
('lease_workflow_since',to_jsonb(public.app_now()),'Mốc bắt đầu thông báo và xử lý hồ sơ hết hạn'),
('preorder_lease_buffer_hours','48','Khoảng an toàn trước khi hết hạn thuê'),
('lease_collection_hours','72','Thời gian thu hồi sau khi hết hạn thuê')
ON CONFLICT DO NOTHING;

ALTER TABLE kiosk_ops.rental_requests ADD COLUMN proposed_lat double precision CHECK(proposed_lat BETWEEN -90 AND 90),
 ADD COLUMN proposed_lng double precision CHECK(proposed_lng BETWEEN -180 AND 180), ADD COLUMN proposed_region text;
CREATE TABLE kiosk_ops.collection_extensions(
 subscription_id uuid PRIMARY KEY REFERENCES identity.subscriptions, until_at timestamptz NOT NULL,
 actor uuid NOT NULL REFERENCES identity.users, reason text NOT NULL, changed_at timestamptz NOT NULL DEFAULT public.app_now()
);

-- Follow contiguous paid periods only, never bridge a gap.
CREATE VIEW flow.lease_window AS
WITH periods AS (
 SELECT k.id,k.seller_id,s.id sid,coalesce(s.period_from_ts,s.period_from::timestamp AT TIME ZONE 'UTC') starts,
 coalesce(s.period_to_ts,s.period_to::timestamp AT TIME ZONE 'UTC') ends
 FROM kiosk_ops.kiosks k JOIN identity.subscriptions s ON s.kiosk_id=k.id AND s.seller_id=k.seller_id
 WHERE s.status IN ('ACTIVE','EXPIRED')
), islands AS (
 SELECT *,max(ends) OVER(PARTITION BY id ORDER BY starts,ends,sid ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) prev FROM periods
), numbered AS (
 SELECT *,sum((prev IS NULL OR prev<starts)::int) OVER(PARTITION BY id ORDER BY starts,ends,sid) grp FROM islands
), latest AS (
 SELECT DISTINCT ON(id) id,seller_id,sid,ends FROM
 (SELECT *,min(starts) OVER(PARTITION BY id,grp) first_start FROM numbered) p
 WHERE first_start<=public.app_now() ORDER BY id,ends DESC,sid
)
SELECT l.*,ends-flow.cfg_hour('preorder_lease_buffer_hours') cutoff,
 greatest(ends+flow.cfg_hour('lease_collection_hours'),e.until_at) collect_by
FROM latest l LEFT JOIN kiosk_ops.collection_extensions e ON e.subscription_id=l.sid;

CREATE OR REPLACE FUNCTION flow.is_kiosk_terminating(p_kiosk uuid) RETURNS boolean LANGUAGE sql STABLE AS $$
 SELECT EXISTS(SELECT FROM kiosk_ops.kiosk_terminations WHERE kiosk_id=p_kiosk AND status IN ('REQUESTED','ACCEPTED'))
$$;

CREATE FUNCTION flow.return_checks(k uuid) RETURNS jsonb LANGUAGE sql STABLE AS $$
 SELECT jsonb_build_object(
 'flowers',(SELECT count(*) FROM kiosk_ops.slots WHERE kiosk_id=k AND bouquet_id IS NOT NULL),
 'slots',(SELECT count(*) FROM kiosk_ops.slots WHERE kiosk_id=k AND (hold_order_id IS NOT NULL OR hold_until IS NOT NULL OR (bouquet_id IS NULL AND status NOT IN ('FREE','RENTED_EMPTY')))),
 'extras',(SELECT coalesce(sum(stock_quantity),0) FROM kiosk_ops.accessories WHERE kiosk_id=k AND stock_quantity>0),
 'orders',(SELECT count(*) FROM ordering.orders o WHERE o.kiosk_id=k AND status IN ('AWAITING_PAYMENT','PAID','DISPENSING')
 AND NOT EXISTS(SELECT FROM ordering.preorder_retrievals r WHERE r.order_id=o.id AND r.state IN ('STORE_READY','COLLECTED'))),
 'requests',(SELECT count(*) FROM ordering.web_requests WHERE kiosk_id=k AND state IN ('REQUESTED','QUOTED')),
 'tasks',(SELECT count(*) FROM kiosk_ops.staff_tasks WHERE kiosk_id=k AND status IN ('ASSIGNED','IN_PROGRESS','SUBMITTED') AND kind<>'KIOSK_REMOVAL')+
 (SELECT count(*) FROM kiosk_ops.slot_maintenance_sessions WHERE kiosk_id=k AND stage NOT IN ('Completed','Recovered')),
 'issues',(SELECT count(*) FROM ordering.disputes WHERE kiosk_id=k AND status='OPEN'),
 'payments',(SELECT count(*) FROM payment.payments p WHERE p.status='PENDING' AND EXISTS
 (SELECT FROM ordering.orders o WHERE o.kiosk_id=k AND (o.checkout_id=p.checkout_id OR o.id=p.order_id)))+
 (SELECT count(*) FROM identity.subscriptions WHERE kiosk_id=k AND status='PENDING_PAYMENT'),
 'unlocks',(SELECT count(*) FROM kiosk_ops.unlock_tokens WHERE kiosk_id=k AND status IN ('ISSUED','SENT','ACKED','OPENED')))
$$;
CREATE FUNCTION flow.before_return() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 PERFORM 1 FROM kiosk_ops.kiosks WHERE id=NEW.kiosk_id FOR UPDATE;
 IF EXISTS(SELECT FROM flow.lease_window w WHERE w.id=NEW.kiosk_id AND w.collect_by<=public.app_now()) THEN
   IF EXISTS(SELECT FROM kiosk_ops.manager_kiosks m WHERE m.manager_id=NEW.requested_by AND m.kiosk_id=NEW.kiosk_id) THEN RETURN NEW; END IF;
   RAISE EXCEPTION 'Tủ đã chuyển cho quản lý xử lý.' USING ERRCODE='40001';
 END IF;
 IF EXISTS(SELECT FROM jsonb_each_text(flow.return_checks(NEW.kiosk_id)) WHERE value::bigint>0) THEN
  RAISE EXCEPTION 'Tủ còn hàng, đơn hoặc công việc chưa xong. Hãy kiểm tra lại trước khi trả tủ.' USING ERRCODE='40001';
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER check_return BEFORE INSERT ON kiosk_ops.kiosk_terminations FOR EACH ROW EXECUTE FUNCTION flow.before_return();

CREATE FUNCTION flow.enforce_preorder_window() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE w flow.lease_window;
BEGIN
 IF NEW.kind<>'CUSTOM' OR NEW.state NOT IN ('REQUESTED','QUOTED','ORDERED') THEN RETURN NEW; END IF;
 IF TG_OP='UPDATE' AND NEW.state=OLD.state AND NEW.pickup_at IS NOT DISTINCT FROM OLD.pickup_at AND NEW.kiosk_id=OLD.kiosk_id THEN RETURN NEW; END IF;
 PERFORM 1 FROM kiosk_ops.kiosks WHERE id=NEW.kiosk_id FOR SHARE;
 SELECT * INTO w FROM flow.lease_window WHERE id=NEW.kiosk_id;
 IF NOT FOUND THEN RETURN NEW; END IF;
 IF TG_OP='UPDATE' AND OLD.state='ORDERED' AND NEW.state='ORDERED' THEN
   IF NEW.pickup_before>w.ends THEN RAISE EXCEPTION 'Tủ không còn đủ 24 giờ nhận hoa. Liên hệ quản lý để xử lý đơn đã thanh toán.'; END IF;
 ELSIF flow.is_kiosk_terminating(NEW.kiosk_id) OR NEW.pickup_at>w.cutoff OR public.app_now()>=w.cutoff THEN
   RAISE EXCEPTION 'Tủ không nhận đơn vào thời gian này. Hãy chọn giờ sớm hơn hoặc tủ khác.';
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER lease_preorder BEFORE INSERT OR UPDATE OF state,pickup_at,kiosk_id ON ordering.web_requests FOR EACH ROW EXECUTE FUNCTION flow.enforce_preorder_window();

CREATE FUNCTION flow.close_expired_quotes() RETURNS void LANGUAGE plpgsql AS $$
DECLARE item record;
BEGIN
 FOR item IN SELECT r.id FROM ordering.web_requests r JOIN flow.lease_window w ON w.id=r.kiosk_id AND w.seller_id=r.seller_id
 WHERE r.kind='CUSTOM' AND r.state IN ('REQUESTED','QUOTED') AND r.order_id IS NULL AND w.ends<=public.app_now()
 AND w.ends>=(SELECT (value #>> '{}')::timestamptz FROM kiosk_ops.system_settings WHERE key='lease_workflow_since') AND r.created_at<=w.ends ORDER BY r.id LIMIT 50 FOR UPDATE OF r SKIP LOCKED LOOP
   PERFORM flow.web_cancel(item.id,flow.sys_user(),'Tủ đã ngừng nhận đơn. Vui lòng chọn tủ khác.');
 END LOOP;
END $$;

CREATE FUNCTION flow.lease_action_guard() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE w flow.lease_window; k uuid; removing boolean:=false;
BEGIN
 k:=NEW.kiosk_id;
 IF k IS NULL THEN RETURN NEW; END IF;
 PERFORM 1 FROM kiosk_ops.kiosks WHERE id=k FOR SHARE;
 SELECT * INTO w FROM flow.lease_window WHERE id=k;
 IF TG_TABLE_NAME='subscriptions' THEN
   IF w.ends+flow.cfg_hour('lease_collection_hours')<=public.app_now() OR flow.is_kiosk_terminating(k) THEN RAISE EXCEPTION 'Đã hết thời gian gia hạn hoặc tủ đang được thu hồi.'; END IF;
   RETURN NEW;
 ELSIF TG_TABLE_NAME='slot_maintenance_sessions' THEN removing:=NEW.action='REMOVE';
 ELSIF TG_TABLE_NAME='accessories' AND TG_OP='UPDATE' THEN removing:=NEW.stock_quantity<OLD.stock_quantity;
 END IF;
 IF (removing AND public.app_now()>=w.collect_by AND NOT (TG_TABLE_NAME='accessories' AND EXISTS(
 SELECT FROM kiosk_ops.kiosk_terminations t JOIN kiosk_ops.manager_kiosks m ON m.manager_id=t.requested_by AND m.kiosk_id=t.kiosk_id
 WHERE t.kiosk_id=k AND t.status='ACCEPTED' AND t.id::text=current_setting('florabot.inventory_check',true)))) OR (NOT removing AND (public.app_now()>=w.ends OR flow.is_kiosk_terminating(k))) THEN
  RAISE EXCEPTION 'Tủ đã hết thời gian cho phép thao tác. Vui lòng liên hệ quản lý.';
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER guard_lease_renew BEFORE INSERT ON identity.subscriptions FOR EACH ROW WHEN(NEW.status='PENDING_PAYMENT') EXECUTE FUNCTION flow.lease_action_guard();
CREATE TRIGGER guard_lease_stock BEFORE INSERT ON kiosk_ops.slot_maintenance_sessions FOR EACH ROW EXECUTE FUNCTION flow.lease_action_guard();
CREATE TRIGGER guard_lease_sale BEFORE INSERT ON ordering.orders FOR EACH ROW WHEN(NEW.status='AWAITING_PAYMENT') EXECUTE FUNCTION flow.lease_action_guard();
CREATE TRIGGER guard_lease_extras BEFORE INSERT OR UPDATE OF stock_quantity ON kiosk_ops.accessories FOR EACH ROW EXECUTE FUNCTION flow.lease_action_guard();
CREATE FUNCTION flow.confirm_return_inventory(k uuid, manager uuid, ticket uuid, evidence uuid, notes text) RETURNS void LANGUAGE plpgsql AS $$
DECLARE slotrow record; extras record;
BEGIN
 IF NOT EXISTS(SELECT FROM flow.lease_window w JOIN kiosk_ops.kiosk_terminations t ON t.kiosk_id=w.id AND t.id=ticket
 JOIN kiosk_ops.manager_kiosks mk ON mk.kiosk_id=t.kiosk_id AND mk.manager_id=t.requested_by
 WHERE w.id=k AND w.collect_by<=public.app_now()) THEN RETURN; END IF;
 PERFORM flow.require_operations_manager(manager);
 IF NOT EXISTS(SELECT FROM kiosk_ops.manager_kiosks WHERE kiosk_id=k AND manager_id=manager)
 OR NOT EXISTS(SELECT FROM kiosk_ops.kiosk_terminations WHERE id=ticket AND status='ACCEPTED')
 THEN RAISE insufficient_privilege; END IF;
 IF evidence IS NULL OR coalesce(length(trim(notes)),0)<10 OR NOT EXISTS(
 SELECT FROM notify.attachments WHERE id=evidence AND owner_id=ticket AND uploaded_by=manager AND phase='EVIDENCE'
 ) THEN RAISE EXCEPTION 'Cần ảnh xác nhận và ghi chú kiểm kê hàng sau thu hồi.' USING ERRCODE='22023'; END IF;
 -- Never touch paid holds or prepaid retrievals. Unresolved customer cases block completion.
 FOR slotrow IN SELECT s.id,s.bouquet_id FROM kiosk_ops.slots s JOIN kiosk_ops.bouquets b ON b.id=s.bouquet_id
 WHERE s.kiosk_id=k AND s.status IN ('STOCKED','PENDING_REMOVAL') AND s.zone='WALK_IN'
 AND s.hold_order_id IS NULL AND s.hold_until IS NULL AND b.status IN ('STOCKED','DAMAGED','EXPIRED')
 AND NOT EXISTS (SELECT FROM ordering.preorder_retrievals r WHERE r.bouquet_id=b.id)
 FOR UPDATE OF s,b LOOP
  UPDATE kiosk_ops.bouquets SET status=CASE WHEN status='STOCKED' THEN 'RETURNED' ELSE status END WHERE id=slotrow.bouquet_id;
  INSERT INTO kiosk_ops.inventory_logs(bouquet_id,slot_id,movement_type,performed_by,reason)
  VALUES(slotrow.bouquet_id,slotrow.id,'RETURN_SELLER',manager,'Kiểm kê bàn giao '||ticket);
  PERFORM flow.release_slot_empty(slotrow.id);
 END LOOP;
 PERFORM set_config('florabot.inventory_check',ticket::text,true);
 FOR extras IN SELECT id,stock_quantity FROM kiosk_ops.accessories WHERE kiosk_id=k AND stock_quantity>0 FOR UPDATE LOOP
  PERFORM flow.audit(manager,'ACCESSORY_COLLECTED','accessories',extras.id,jsonb_build_object('quantity',extras.stock_quantity,'ticket',ticket,'proof',evidence));
  UPDATE kiosk_ops.accessories SET stock_quantity=0 WHERE id=extras.id;
 END LOOP;
 PERFORM set_config('florabot.inventory_check','',true);
END $$;

-- Preserve existing function signatures, ACLs and custom business rules. Abort on incompatible definitions.
DO $patch$
DECLARE r record; body text; needle text; replacement text;
BEGIN
 FOR r IN SELECT * FROM (VALUES
 ('rental_action',2,$a$b->>'encrypted') RETURNING id INTO result;$a$,$a$b->>'encrypted') RETURNING id INTO result;
    IF nullif(b->>'lat','') IS NOT NULL OR nullif(b->>'lng','') IS NOT NULL THEN
      IF nullif(b->>'lat','') IS NULL OR nullif(b->>'lng','') IS NULL THEN RAISE EXCEPTION 'Cần chọn đủ vị trí trên bản đồ.'; END IF;
      UPDATE kiosk_ops.rental_requests SET proposed_lat=(b->>'lat')::float8,proposed_lng=(b->>'lng')::float8,
        proposed_region=left(nullif(trim(b->>'region'),''),50) WHERE id=result;
    END IF;$a$),
 ('rental_board',1,$a$'address',r.address,$a$,$a$'address',r.address,'lat',r.proposed_lat,'lng',r.proposed_lng,'region',r.proposed_region,$a$),
 ('slot_sellable',2,'AND flow.kiosk_package_valid(k.id)','AND flow.kiosk_package_valid(k.id) AND NOT flow.is_kiosk_terminating(k.id)'),
 ('get_kiosk_preorder_availability',1,'IF NOT v_has_active_lease THEN',
 'IF NOT v_has_active_lease OR EXISTS(SELECT FROM flow.lease_window lw WHERE lw.id=p_kiosk AND lw.cutoff<public.app_now()+interval ''1 hour'') THEN'),
 ('preorder_load_scope',4,'AND NOT flow.is_kiosk_terminating(k.id)',
 'AND NOT flow.is_kiosk_terminating(k.id) AND NOT EXISTS(SELECT FROM flow.lease_window lw WHERE lw.id=k.id AND lw.ends<public.app_now()+interval ''24 hours'')'),
 ('roll_subscriptions',3,'WHERE sub.status = ''EXPIRED'' AND sub.kiosk_id IS NOT NULL','WHERE false AND sub.status = ''EXPIRED'' AND sub.kiosk_id IS NOT NULL'),
 ('request_kiosk_termination',4,'OR v_seller_status <> ''ACTIVE'' THEN','OR v_seller_status NOT IN (''ACTIVE'',''PAST_DUE'') THEN'),
 ('complete_kiosk_termination',4,$a$IF EXISTS (
    SELECT 1 FROM kiosk_ops.slots
    WHERE kiosk_id = v_kiosk_id$a$,$a$PERFORM flow.confirm_return_inventory(v_kiosk_id,p_manager,p_id,p_evidence_id,p_notes);
  IF EXISTS (
    SELECT 1 FROM kiosk_ops.slots
    WHERE kiosk_id = v_kiosk_id$a$),
 ('complete_kiosk_termination',4,'FROM ordering.orders WHERE kiosk_id = v_kiosk_id AND status IN (''AWAITING_PAYMENT'', ''PAID'', ''DISPENSING'')',
 'FROM ordering.orders o WHERE o.kiosk_id = v_kiosk_id AND o.status IN (''AWAITING_PAYMENT'', ''PAID'', ''DISPENSING'') AND NOT EXISTS(SELECT FROM ordering.preorder_retrievals rr WHERE rr.order_id=o.id AND rr.state IN (''STORE_READY'',''COLLECTED''))'),
 ('complete_kiosk_termination',4,'FROM ordering.web_requests WHERE kiosk_id = v_kiosk_id AND state IN (''REQUESTED'', ''QUOTED'', ''ORDERED'')',
 'FROM ordering.web_requests w WHERE w.kiosk_id = v_kiosk_id AND (w.state IN (''REQUESTED'', ''QUOTED'') OR (w.state=''ORDERED'' AND EXISTS (SELECT FROM ordering.orders o WHERE o.id=w.order_id AND o.status IN (''PAID'',''DISPENSING'',''AWAITING_PAYMENT''))))'),
 ('complete_kiosk_termination',4,$a$UPDATE kiosk_ops.kiosks SET seller_id = NULL, updated_at = v_now
  WHERE id = v_kiosk_id AND seller_id = v_seller_id;$a$,$a$UPDATE kiosk_ops.kiosks SET seller_id = NULL, updated_at = v_now
  WHERE id = v_kiosk_id AND seller_id = v_seller_id;
  IF EXISTS (SELECT FROM kiosk_ops.kiosks WHERE id=v_kiosk_id AND rental_type_id IS NOT NULL AND seller_id IS NULL) THEN
    UPDATE kiosk_ops.kiosks SET warehouse_state='STOCK',status='OFFLINE',updated_at=v_now WHERE id=v_kiosk_id AND seller_id IS NULL AND rental_type_id IS NOT NULL;
    PERFORM set_config('florabot.manager_rental_inventory_update',p_manager::text,true);
    UPDATE kiosk_ops.slots SET zone='WALK_IN',row_version=row_version+1,updated_at=v_now WHERE kiosk_id=v_kiosk_id AND status='FREE';
    PERFORM set_config('florabot.manager_rental_inventory_update','',true);
  END IF;$a$),
 ) x(fn,argc,needle,replacement)
 LOOP
 SELECT replace(pg_get_functiondef(oid),chr(13),'') INTO STRICT body FROM pg_proc WHERE proname=r.fn AND pronargs=r.argc AND pronamespace='flow'::regnamespace;
 needle:=replace(r.needle,chr(13),'');
 replacement:=replace(r.replacement,chr(13),'');
 IF strpos(body,needle)=0 THEN RAISE EXCEPTION 'Verify function % before upgrading',r.fn; END IF;
 EXECUTE replace(body,needle,replacement);
 END LOOP;
END $patch$;

CREATE OR REPLACE FUNCTION flow.roll_subscriptions(p_today date DEFAULT NULL,p_seller uuid DEFAULT NULL) RETURNS integer
LANGUAGE sql AS $$SELECT flow.roll_subscriptions(p_today,p_seller,NULL::timestamptz)$$;

CREATE VIEW flow.lease_alerts AS
SELECT w.id,w.seller_id,w.sid, CASE
 WHEN public.app_now()>=collect_by THEN 'Hết thời gian thu hồi. Liên hệ quản lý để bàn giao tủ.'
 WHEN public.app_now()>=collect_by-interval '6 hours' THEN 'Còn tối đa 6 giờ để thu hồi hàng.'
 WHEN public.app_now()>=collect_by-interval '24 hours' THEN 'Còn tối đa 24 giờ để thu hồi hàng.'
 WHEN public.app_now()>=ends THEN 'Đã hết hạn thuê. Chỉ thu hồi hàng hoặc gia hạn.'
 WHEN public.app_now()>=ends-interval '24 hours' THEN 'Còn tối đa 24 giờ trước khi ngừng bán.'
 WHEN public.app_now()>=cutoff THEN 'Đã ngừng nhận đơn đặt trước mới.'
 WHEN public.app_now()>=ends-interval '3 days' THEN 'Sắp ngừng nhận đơn đặt trước.'
 WHEN public.app_now()>=ends-interval '7 days' THEN 'Còn tối đa 7 ngày thuê. Kiểm tra đơn và hàng tồn.'
 ELSE 'Hợp đồng còn tối đa 30 ngày. Kiểm tra thời hạn gia hạn.' END notice
FROM flow.lease_window w WHERE ends<=public.app_now()+interval '30 days'
UNION ALL
SELECT p.kiosk_id,p.seller_id,p.request_id,CASE WHEN p.created_at<=public.app_now()-interval '24 hours'
 THEN 'Quá 24 giờ chưa thu hồi hoa đặt trước. Cần quản lý hỗ trợ.'
 ELSE 'Đã 12 giờ chưa thu hồi hoa đặt trước. Hãy thu hồi ngay.' END
FROM ordering.preorder_retrievals p WHERE p.state IN ('PENDING_ASSIGNMENT','ASSIGNED','SELF_ASSIGNED')
 AND p.created_at<=public.app_now()-interval '12 hours'
UNION ALL
SELECT r.kiosk_id,r.seller_id,r.id,'Đơn đã thanh toán chưa nạp hoa, không đủ 24 giờ nhận. Liên hệ khách và quản lý để chuyển tủ hoặc hoàn tiền.'
FROM ordering.web_requests r JOIN ordering.orders o ON o.id=r.order_id JOIN flow.lease_window w ON w.id=r.kiosk_id
WHERE r.state='ORDERED' AND o.status='PAID' AND w.ends<public.app_now()+interval '24 hours'
AND NOT EXISTS(SELECT FROM ordering.order_items i WHERE i.order_id=o.id AND i.item_type='BOUQUET');

CREATE TABLE notify.lease_email_log(
 event_id uuid, recipient uuid, notice text, sent_at timestamptz DEFAULT public.app_now(), PRIMARY KEY(event_id,recipient,notice)
);
CREATE FUNCTION flow.lease_board(actor uuid) RETURNS jsonb LANGUAGE sql STABLE AS $$
 SELECT coalesce(jsonb_agg(jsonb_build_object('id',k.id,'code',k.code,'name',k.name,'ends',w.ends,'collectBy',w.collect_by,
 'cutoff',w.cutoff,'checks',flow.return_checks(k.id),'terminating',flow.is_kiosk_terminating(k.id),
 'alerts',coalesce((SELECT jsonb_agg(jsonb_build_object('id',a.sid,'message',a.notice)) FROM flow.lease_alerts a WHERE a.id=k.id AND a.seller_id=k.seller_id),'[]')) ORDER BY k.code),'[]')
 FROM identity.users u JOIN kiosk_ops.kiosks k ON k.seller_id IS NOT NULL
 LEFT JOIN flow.lease_window w ON w.id=k.id
 WHERE u.id=actor AND u.status='ACTIVE' AND
 ((u.role IN ('SELLER','SELLER_STAFF') AND k.seller_id=u.seller_id) OR
 (u.role='OPERATIONS_MANAGER' AND EXISTS(SELECT FROM kiosk_ops.manager_kiosks m WHERE m.kiosk_id=k.id AND m.manager_id=actor)))
$$;
CREATE FUNCTION flow.manage_collection(actor uuid,k uuid,reason text,extend_time boolean) RETURNS uuid LANGUAGE plpgsql AS $$
DECLARE w flow.lease_window; result uuid;
BEGIN
 PERFORM flow.require_operations_manager(actor);
 PERFORM 1 FROM kiosk_ops.kiosks WHERE id=k FOR UPDATE;
 IF NOT EXISTS(SELECT FROM kiosk_ops.manager_kiosks WHERE manager_id=actor AND kiosk_id=k) THEN RAISE insufficient_privilege; END IF;
 SELECT * INTO STRICT w FROM flow.lease_window WHERE id=k AND ends<=public.app_now();
 IF length(trim(coalesce(reason,''))) NOT BETWEEN 10 AND 500 OR flow.is_kiosk_terminating(k) THEN RAISE EXCEPTION 'Kiểm tra lý do và hồ sơ thu hồi hiện tại.'; END IF;
 IF extend_time THEN
 INSERT INTO kiosk_ops.collection_extensions VALUES(w.sid,greatest(public.app_now(),w.collect_by)+interval '24 hours',actor,reason,public.app_now());
 result:=w.sid;
 ELSE
 IF w.collect_by>public.app_now() THEN RAISE EXCEPTION 'Chưa hết thời gian thu hồi.'; END IF;
 INSERT INTO kiosk_ops.kiosk_terminations(kiosk_id,seller_id,requested_by,reason,status,version)
 VALUES(k,w.seller_id,actor,'[Thu hồi hết hạn] '||reason,'REQUESTED',1) RETURNING id INTO result;
 END IF;
 PERFORM flow.audit(actor,'LEASE_COLLECTION','kiosks',k,jsonb_build_object('extend',extend_time,'reason',reason,'reference',result));
 RETURN result;
END $$;
COMMIT;
