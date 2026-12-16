-- Apply after 20261216_1045_rental_inventory_types.sql.
-- A Manager owns each warehouse kiosk created by the existing rental API.
BEGIN;

-- Let the Manager identify their assigned kiosks after a page reload without
-- exposing another Manager's identity or changing the existing inventory list.
CREATE OR REPLACE FUNCTION flow.rental_board(actor uuid) RETURNS jsonb LANGUAGE plpgsql STABLE AS $$
DECLARE u identity.users; manager boolean;
BEGIN
 SELECT * INTO STRICT u FROM identity.users WHERE id=actor AND status='ACTIVE';
 manager:=u.role IN ('ADMIN','OPERATIONS_MANAGER');
 IF NOT manager AND u.role NOT IN ('SELLER','CUSTOMER') THEN RAISE insufficient_privilege; END IF;
 RETURN jsonb_build_object(
 'configured',EXISTS(SELECT FROM kiosk_ops.rental_types), 'types',coalesce((SELECT jsonb_agg(to_jsonb(t)||jsonb_build_object('available',
 (SELECT count(*) FROM flow.rental_stock k WHERE k.rental_type_id=t.id AND k.state='STOCK')) ORDER BY slots)
 FROM kiosk_ops.rental_types t WHERE manager OR t.enabled),'[]'),
 'units',coalesce((SELECT jsonb_agg(jsonb_build_object('id',k.id,'code',k.code,'name',k.name,'typeId',k.rental_type_id,
 'nextFee',(SELECT fee FROM kiosk_ops.rental_types WHERE id=k.rental_type_id), 'state',coalesce(s.state,'RENTED'),
 'slots',(SELECT count(*) FROM kiosk_ops.slots WHERE kiosk_id=k.id),
 'managedByMe',(u.role='OPERATIONS_MANAGER' AND EXISTS
  (SELECT 1 FROM kiosk_ops.manager_kiosks m WHERE m.kiosk_id=k.id AND m.manager_id=actor))) ORDER BY k.code)
 FROM kiosk_ops.kiosks k LEFT JOIN flow.rental_stock s ON s.id=k.id
 WHERE (manager AND k.rental_type_id IS NOT NULL) OR (u.role='SELLER' AND k.seller_id=u.seller_id AND flow.kiosk_package_valid(k.id))),'[]'),
 'requests',coalesce((SELECT jsonb_agg(jsonb_build_object('id',r.id,'typeId',r.type_id,'typeName',t.name,
 'name',r.desired_name,'address',r.address,'phone',r.phone,'walk',r.walk,'note',r.note,'shop',r.shop,
 'state',r.state,'reason',r.reason,'deadline',r.deadline,'status',a.status,'applicationId',a.id) ORDER BY r.submitted DESC)
 FROM kiosk_ops.rental_requests r JOIN kiosk_ops.rental_types t ON t.id=r.type_id
 LEFT JOIN kiosk_ops.kiosk_applications a ON a.id=r.application_id
 WHERE (manager AND r.state='WAITING') OR r.owner_id=actor),'[]'));
END $$;

-- Keep batch creation, Manager scope, and audit in one database operation.
-- The API receives every created ID so it can queue MQTT provisioning atomically.
CREATE OR REPLACE FUNCTION flow.create_manager_rental_stock(p_actor uuid,p_type uuid,p_count integer)
RETURNS uuid[] LANGUAGE plpgsql AS $$
DECLARE
 t kiosk_ops.rental_types; code text; result uuid; created uuid[]:=ARRAY[]::uuid[];
BEGIN
 PERFORM flow.require_operations_manager(p_actor);
 SELECT * INTO STRICT t FROM kiosk_ops.rental_types WHERE id=p_type FOR SHARE;
 IF p_count IS NULL OR p_count NOT BETWEEN 1 AND 50 THEN RAISE EXCEPTION 'Nhập từ 1 đến 50 tủ.'; END IF;
 FOR i IN 1..p_count LOOP
  code:='FB-'||t.slots||'-'||upper(left(gen_random_uuid()::text,8));
  result:=flow.enroll_manager_rental_kiosk(code,t.name,code,'esp32-'||code,'Kho','Trong kho',0,0,
   t.slots,0,t.fee,encode(sha256(gen_random_uuid()::text::bytea),'hex'),p_actor);
  UPDATE kiosk_ops.kiosks SET rental_type_id=t.id,warehouse_state='STOCK',latitude=NULL,longitude=NULL,annual_rental_price=NULL WHERE id=result;
  INSERT INTO kiosk_ops.manager_kiosks(manager_id,kiosk_id) VALUES(p_actor,result);
  PERFORM flow.audit(p_actor,'KIOSK_MANAGER_AUTO_ASSIGNED','kiosks',result,'{}'::jsonb);
  created:=array_append(created,result);
 END LOOP;
 PERFORM flow.audit(p_actor,'RENTAL_ADD','rental_requests',created[array_length(created,1)],
  jsonb_build_object('oldFee',t.fee,'fee',NULL,'count',p_count,'type',p_type,'application',NULL,'name',NULL));
 RETURN created;
END $$;

CREATE OR REPLACE FUNCTION flow.rental_action(actor uuid, b jsonb) RETURNS uuid LANGUAGE plpgsql AS $$
DECLARE
 u identity.users; t kiosk_ops.rental_types; k kiosk_ops.kiosks; r kiosk_ops.rental_requests;
 action text:=b->>'action'; target uuid:=nullif(b->>'id','')::uuid;
 label text:=nullif(trim(b->>'name'),''); addr text:=nullif(trim(b->>'address'),'');
 why text:=nullif(trim(b->>'reason'),''); n int:= (b->>'count')::int;
 w int:=(b->>'walk')::int; result uuid; app uuid; created uuid[];
BEGIN
 SELECT * INTO STRICT u FROM identity.users WHERE id=actor AND status='ACTIVE' FOR SHARE;
 IF label IS NOT NULL AND length(label)<2 THEN RAISE EXCEPTION 'Tên cần ít nhất 2 ký tự.'; END IF;
 IF length(label)>100 OR length(addr)>200 OR length(why)>500 THEN RAISE EXCEPTION 'Thông tin quá dài.'; END IF;
 IF action='type' THEN
  IF u.role NOT IN ('ADMIN','OPERATIONS_MANAGER') THEN RAISE insufficient_privilege; END IF;
  IF target IS NULL THEN
   INSERT INTO kiosk_ops.rental_types(name,slots,fee,description,image)
   VALUES(label,(b->>'slots')::int,(b->>'fee')::bigint,left(b->>'description',500),left(b->>'image',1000)) RETURNING id INTO result;
  ELSE
   SELECT * INTO STRICT t FROM kiosk_ops.rental_types WHERE id=target FOR UPDATE;
   UPDATE kiosk_ops.rental_types SET name=label,fee=(b->>'fee')::bigint,enabled=(b->>'enabled')::boolean,
     description=coalesce(left(b->>'description',500),description),image=coalesce(left(b->>'image',1000),image)
   WHERE id=target RETURNING id INTO result;
   UPDATE kiosk_ops.kiosks SET name=label WHERE rental_type_id=target AND warehouse_state='STOCK' AND seller_id IS NULL;
  END IF;
 ELSIF action='add' THEN
  created:=flow.create_manager_rental_stock(actor,target,n);
  RETURN created[array_length(created,1)];
 ELSIF action='request' THEN
  IF u.role NOT IN ('SELLER','CUSTOMER') THEN RAISE insufficient_privilege; END IF;
  IF u.role='SELLER' AND NOT EXISTS(SELECT FROM identity.sellers WHERE id=u.seller_id AND status IN ('ACTIVE','PAST_DUE')) THEN
   RAISE EXCEPTION 'Shop chưa đủ điều kiện thuê thêm tủ. Vui lòng kiểm tra trạng thái shop.';
  END IF;
  PERFORM pg_advisory_xact_lock(hashtextextended('requested-kiosk:'||coalesce(u.seller_id,actor)::text,0));
  SELECT * INTO STRICT t FROM kiosk_ops.rental_types WHERE id=target AND enabled FOR SHARE;
  IF NOT EXISTS(SELECT FROM flow.rental_stock WHERE rental_type_id=t.id AND state='STOCK') THEN RAISE EXCEPTION 'Loại tủ này đã hết hàng.'; END IF;
  IF addr IS NULL OR w IS NULL OR w NOT BETWEEN 0 AND t.slots OR coalesce(b->>'phone','') !~ '^0[35789][0-9]{8}$' THEN RAISE EXCEPTION 'Kiểm tra địa chỉ, số điện thoại và số ô.'; END IF;
  IF EXISTS(SELECT FROM kiosk_ops.kiosk_applications WHERE (customer_id=actor OR seller_id=u.seller_id)
    AND status IN ('AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED','INSTALLING','AWAITING_HANDOVER')) THEN RAISE EXCEPTION 'Bạn có hồ sơ đang xử lý.'; END IF;
  INSERT INTO kiosk_ops.rental_requests(owner_id,type_id,desired_name,address,phone,walk,note,shop,email,bank,holder,account_enc)
    VALUES(actor,target,label,addr,b->>'phone',w,left(b->>'note',500),coalesce((SELECT shop_name FROM identity.sellers WHERE id=u.seller_id),b->>'shop'),b->>'email',b->>'bank',b->>'holder',b->>'encrypted') RETURNING id INTO result;
 ELSIF action IN ('approve','reject','cancel') THEN
  SELECT * INTO STRICT r FROM kiosk_ops.rental_requests WHERE id=target AND state='WAITING' FOR UPDATE;
  result:=target;
  IF action='cancel' THEN
   IF r.owner_id<>actor THEN RAISE insufficient_privilege; END IF;
   UPDATE kiosk_ops.rental_requests SET state='CANCELLED',account_enc=NULL WHERE id=target;
  ELSE
   PERFORM flow.require_operations_manager(actor);
   IF action='reject' THEN
    IF why IS NULL THEN RAISE EXCEPTION 'Hãy nhập lý do từ chối.'; END IF;
    UPDATE kiosk_ops.rental_requests SET state='REJECTED',reason=why,reviewer=actor,account_enc=NULL WHERE id=target;
   ELSE
    SELECT * INTO STRICT t FROM kiosk_ops.rental_types WHERE id=r.type_id AND enabled FOR SHARE;
    SELECT * INTO STRICT k FROM kiosk_ops.kiosks WHERE id=(b->>'unit')::uuid AND rental_type_id=t.id FOR UPDATE;
    IF NOT EXISTS(SELECT FROM flow.rental_stock WHERE id=k.id AND state='STOCK') OR addr IS NULL OR (b->>'fee')::bigint IS DISTINCT FROM t.fee THEN RAISE EXCEPTION 'Kiểm tra lại tủ, địa chỉ và giá thuê.'; END IF;
    UPDATE kiosk_ops.kiosks SET warehouse_state='RESERVED' WHERE id=k.id;
    PERFORM flow.update_manager_rental_kiosk(k.id,coalesce(r.desired_name,t.name),addr,coalesce(nullif(trim(b->>'region'),''),'VN'),
      (b->>'lat')::float8,(b->>'lng')::float8,r.walk,t.slots-r.walk,t.fee,actor);
    PERFORM set_config('florabot.approved_unit',k.id::text,true);
    app:=flow.request_kiosk_inventory_application(r.owner_id,k.id,r.shop,r.phone,r.email,r.bank,r.holder,r.account_enc,
        (SELECT seller_id FROM identity.users WHERE id=r.owner_id AND role='SELLER'));
    PERFORM set_config('florabot.approved_unit','',true);
    UPDATE kiosk_ops.kiosk_applications SET phone=r.phone WHERE id=app;
    UPDATE kiosk_ops.rental_requests SET state='APPROVED',reviewer=actor,application_id=app,deadline=now()+interval '24 hours',account_enc=NULL WHERE id=target;
   END IF;
  END IF;
 ELSIF action='rename' THEN
  IF u.role<>'SELLER' THEN RAISE insufficient_privilege; END IF;
  UPDATE kiosk_ops.kiosks SET name=coalesce(label,(SELECT name FROM kiosk_ops.rental_types WHERE id=rental_type_id)),updated_at=now()
   WHERE id=target AND seller_id=u.seller_id AND flow.kiosk_package_valid(target) AND NOT flow.is_kiosk_terminating(target)
    AND EXISTS(SELECT FROM identity.subscriptions WHERE kiosk_id=target AND seller_id=u.seller_id AND status='ACTIVE')
   RETURNING id INTO STRICT result;
 ELSE
  PERFORM flow.require_operations_manager(actor);
  SELECT * INTO STRICT k FROM kiosk_ops.kiosks WHERE id=target AND seller_id IS NULL AND rental_type_id IS NOT NULL FOR UPDATE;
  IF NOT ((action IN ('REPAIR','RETIRED') AND k.warehouse_state IN ('STOCK','INSPECTION','REPAIR'))
    OR (action='STOCK' AND k.warehouse_state IN ('REPAIR','INSPECTION'))) OR action IS NULL THEN RAISE EXCEPTION 'Không thể chuyển trạng thái tủ.'; END IF;
  UPDATE kiosk_ops.kiosks SET warehouse_state=action,status=CASE action WHEN 'RETIRED' THEN 'DISABLED' WHEN 'REPAIR' THEN 'MAINTENANCE' ELSE 'OFFLINE' END WHERE id=target;
  IF action='STOCK' AND NOT EXISTS(SELECT FROM flow.rental_stock WHERE id=target AND state='STOCK') THEN RAISE EXCEPTION 'Tủ chưa thu hồi xong.'; END IF;
  IF action='STOCK' THEN
   PERFORM set_config('florabot.manager_rental_inventory_update',actor::text,true);
   UPDATE kiosk_ops.slots SET zone='WALK_IN',row_version=row_version+1 WHERE kiosk_id=target AND status='FREE';
   PERFORM set_config('florabot.manager_rental_inventory_update','',true);
  END IF;
  result:=target;
 END IF;
 PERFORM flow.audit(actor,'RENTAL_'||upper(action),'rental_requests',result,jsonb_build_object('oldFee',t.fee,'fee',b->>'fee','count',n,'type',target,'application',app,'name',label));
 RETURN result;
END $$;
-- Restore ownership for warehouse units created before this change. Respect any
-- existing assignment and only use an active Manager recorded in the creation audit.
WITH created AS (
  SELECT DISTINCT ON (a.entity_id) a.entity_id AS kiosk_id, a.actor_id AS manager_id
  FROM notify.audit_logs a
  JOIN kiosk_ops.kiosks k ON k.id=a.entity_id
  JOIN identity.users u ON u.id=a.actor_id
    AND u.role='OPERATIONS_MANAGER' AND u.status='ACTIVE'
  WHERE a.action='KIOSK_RENTAL_OFFER_CREATED' AND a.entity_type='kiosks'
    AND k.rental_type_id IS NOT NULL AND k.warehouse_state='STOCK'
    AND k.seller_id IS NULL
  ORDER BY a.entity_id,a.id
), assigned AS (
  INSERT INTO kiosk_ops.manager_kiosks(manager_id,kiosk_id)
  SELECT c.manager_id,c.kiosk_id FROM created c
  WHERE NOT EXISTS (SELECT 1 FROM kiosk_ops.manager_kiosks m WHERE m.kiosk_id=c.kiosk_id)
  ON CONFLICT (kiosk_id) DO NOTHING
  RETURNING manager_id,kiosk_id
)
INSERT INTO notify.audit_logs(actor_type,actor_id,action,entity_type,entity_id,payload)
SELECT 'SYSTEM',NULL,'KIOSK_MANAGER_AUTO_ASSIGNED','kiosks',kiosk_id,
       jsonb_build_object('managerId',manager_id) FROM assigned;

COMMIT;
