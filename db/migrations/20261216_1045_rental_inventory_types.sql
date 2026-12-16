-- Apply after 20261215_2035_seller_slot_switching.sql. All existing leases keep their snapshots.
BEGIN;
CREATE TABLE kiosk_ops.rental_types(
 id uuid PRIMARY KEY DEFAULT public.uuid_v7(), name text NOT NULL CHECK(length(trim(name)) BETWEEN 2 AND 100),
 slots int UNIQUE NOT NULL CHECK(slots BETWEEN 1 AND 50), fee bigint NOT NULL CHECK(fee BETWEEN 1 AND 9007199254740991),
 enabled boolean NOT NULL DEFAULT true, description text, image text);
CREATE UNIQUE INDEX rental_type_name ON kiosk_ops.rental_types(lower(trim(name)));
ALTER TABLE kiosk_ops.kiosks ADD COLUMN rental_type_id uuid REFERENCES kiosk_ops.rental_types,
 ADD COLUMN warehouse_state text CHECK(warehouse_state IN ('STOCK','RESERVED','INSPECTION','REPAIR','RETIRED'));
CREATE TABLE kiosk_ops.rental_requests(
 id uuid PRIMARY KEY DEFAULT public.uuid_v7(), owner_id uuid NOT NULL REFERENCES identity.users,
 type_id uuid NOT NULL REFERENCES kiosk_ops.rental_types, submitted timestamptz NOT NULL DEFAULT now(),
 state text NOT NULL DEFAULT 'WAITING' CHECK(state IN ('WAITING','APPROVED','REJECTED','CANCELLED','EXPIRED')),
 desired_name text, address text NOT NULL, phone text NOT NULL, walk int NOT NULL, note text,
 shop text,email text,bank text,holder text,account_enc text,
 reviewer uuid REFERENCES identity.users, reason text, deadline timestamptz,
 application_id uuid UNIQUE REFERENCES kiosk_ops.kiosk_applications);
CREATE UNIQUE INDEX rental_waiting ON kiosk_ops.rental_requests(owner_id) WHERE state='WAITING';
ALTER TABLE kiosk_ops.kiosk_applications DROP CONSTRAINT chk_kiosk_app_status,
 ADD CONSTRAINT chk_kiosk_app_status CHECK(status IN ('AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED','INSTALLING','AWAITING_HANDOVER','ACTIVE','CANCELLED','REFUND_PENDING','REFUNDED','REJECTED','RETURNED')),
 ADD COLUMN released_before_payment boolean NOT NULL DEFAULT false;
-- Late receipts are refund liabilities, never new reservations.
CREATE UNIQUE INDEX rental_reserved_unit ON kiosk_ops.kiosk_applications(assigned_kiosk_id)
 WHERE NOT released_before_payment AND assigned_kiosk_id IS NOT NULL AND status IN
 ('AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED','INSTALLING','AWAITING_HANDOVER','ACTIVE','REFUND_PENDING');
CREATE UNIQUE INDEX rental_reserved_seller ON kiosk_ops.kiosk_applications(seller_id)
 WHERE NOT released_before_payment AND seller_id IS NOT NULL AND status IN
 ('AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED','INSTALLING','AWAITING_HANDOVER','REFUND_PENDING');
DROP INDEX kiosk_ops.uq_kiosk_applications_reserved_inventory;
DROP INDEX kiosk_ops.uq_kiosk_applications_seller_inflight;
CREATE VIEW flow.rental_stock AS
 SELECT k.id,k.rental_type_id,k.code,k.name,
 CASE WHEN k.status='DISABLED' THEN 'RETIRED'
 WHEN k.seller_id IS NOT NULL THEN 'RENTED'
 WHEN k.warehouse_state<>'STOCK' THEN k.warehouse_state
 WHEN k.status='MAINTENANCE' OR k.requested_application_id IS NOT NULL
 OR (SELECT count(*) FROM kiosk_ops.slots s WHERE s.kiosk_id=k.id AND s.status='FREE'
 AND s.current_seller_id IS NULL AND s.bouquet_id IS NULL AND s.hold_until IS NULL AND s.hold_order_id IS NULL
 AND NOT EXISTS(SELECT FROM kiosk_ops.slot_assignments a WHERE a.slot_id=s.id AND a.status='ACTIVE'))<>t.slots
 OR EXISTS(SELECT FROM kiosk_ops.kiosk_applications a WHERE a.assigned_kiosk_id=k.id AND NOT a.released_before_payment
 AND a.status IN ('AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED','INSTALLING','AWAITING_HANDOVER','ACTIVE','REFUND_PENDING'))
 THEN 'INSPECTION' ELSE 'STOCK' END state
 FROM kiosk_ops.kiosks k JOIN kiosk_ops.rental_types t ON t.id=k.rental_type_id;

CREATE FUNCTION flow.rental_board(actor uuid) RETURNS jsonb LANGUAGE plpgsql STABLE AS $$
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
 'nextFee',(SELECT fee FROM kiosk_ops.rental_types WHERE id=k.rental_type_id), 'state',coalesce(s.state,'RENTED'),'slots',(SELECT count(*) FROM kiosk_ops.slots WHERE kiosk_id=k.id)) ORDER BY k.code)
 FROM kiosk_ops.kiosks k LEFT JOIN flow.rental_stock s ON s.id=k.id
 WHERE (manager AND k.rental_type_id IS NOT NULL) OR (u.role='SELLER' AND k.seller_id=u.seller_id AND flow.kiosk_package_valid(k.id))),'[]'),
 'requests',coalesce((SELECT jsonb_agg(jsonb_build_object('id',r.id,'typeId',r.type_id,'typeName',t.name,
 'name',r.desired_name,'address',r.address,'phone',r.phone,'walk',r.walk,'note',r.note,'shop',r.shop,
 'state',r.state,'reason',r.reason,'deadline',r.deadline,'status',a.status,'applicationId',a.id) ORDER BY r.submitted DESC)
 FROM kiosk_ops.rental_requests r JOIN kiosk_ops.rental_types t ON t.id=r.type_id
 LEFT JOIN kiosk_ops.kiosk_applications a ON a.id=r.application_id
 WHERE (manager AND r.state='WAITING') OR r.owner_id=actor),'[]'));
END $$;

CREATE FUNCTION flow.rental_action(actor uuid, b jsonb) RETURNS uuid LANGUAGE plpgsql AS $$
DECLARE
 u identity.users; t kiosk_ops.rental_types; k kiosk_ops.kiosks; r kiosk_ops.rental_requests;
 action text:=b->>'action'; target uuid:=nullif(b->>'id','')::uuid;
 label text:=nullif(trim(b->>'name'),''); addr text:=nullif(trim(b->>'address'),'');
 why text:=nullif(trim(b->>'reason'),''); n int:= (b->>'count')::int;
 w int:=(b->>'walk')::int; code text; result uuid; app uuid;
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
  PERFORM flow.require_operations_manager(actor);
  SELECT * INTO STRICT t FROM kiosk_ops.rental_types WHERE id=target FOR SHARE;
  IF n IS NULL OR n NOT BETWEEN 1 AND 50 THEN RAISE EXCEPTION 'Nhập từ 1 đến 50 tủ.'; END IF;
  FOR i IN 1..n LOOP
   code:='FB-'||t.slots||'-'||upper(left(gen_random_uuid()::text,8));
   result:=flow.enroll_manager_rental_kiosk(code,t.name,code,'esp32-'||code,'Kho','Trong kho',0,0,
    t.slots,0,t.fee,encode(sha256(gen_random_uuid()::text::bytea),'hex'),actor);
   UPDATE kiosk_ops.kiosks SET rental_type_id=t.id,warehouse_state='STOCK',latitude=NULL,longitude=NULL,annual_rental_price=NULL WHERE id=result;
  END LOOP;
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
CREATE FUNCTION flow.rental_reset() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF OLD.rental_type_id IS NOT NULL AND OLD.seller_id IS NOT NULL AND NEW.seller_id IS NULL THEN
   UPDATE kiosk_ops.kiosk_applications SET status='RETURNED', updated_at=now()
    WHERE assigned_kiosk_id=OLD.id AND seller_id=OLD.seller_id AND status='ACTIVE';
   NEW.warehouse_state:='INSPECTION';
   NEW.requested_application_id:=NULL;
   NEW.api_key_hash:=encode(sha256(gen_random_uuid()::text::bytea),'hex');
 END IF;
 IF NEW.rental_type_id IS NOT NULL AND NEW.seller_id IS NULL AND NEW.warehouse_state IN ('INSPECTION','REPAIR','STOCK','RETIRED') THEN
   NEW.name:=(SELECT name FROM kiosk_ops.rental_types WHERE id=NEW.rental_type_id);
   NEW.latitude:=NULL; NEW.longitude:=NULL; NEW.address:='Trong kho'; NEW.region:='Kho'; NEW.annual_rental_price:=NULL;
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER rental_reset BEFORE UPDATE ON kiosk_ops.kiosks FOR EACH ROW EXECUTE FUNCTION flow.rental_reset();

CREATE FUNCTION flow.rental_progress() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE r kiosk_ops.rental_requests;
BEGIN
 SELECT * INTO r FROM kiosk_ops.rental_requests WHERE application_id=NEW.id;
 IF NOT FOUND THEN RETURN NEW; END IF;
 IF NEW.released_before_payment AND OLD.status<>'AWAITING_PAYMENT' THEN RETURN NEW; END IF;
 IF NEW.status='PAID_REVIEW' AND OLD.status='AWAITING_PAYMENT' THEN
  PERFORM flow.kiosk_application_confirm(NEW.id,r.reviewer,'Đã duyệt trước khi thanh toán');
 ELSIF NEW.status IN ('CANCELLED','REJECTED','REFUNDED') AND OLD.status NOT IN ('CANCELLED','REJECTED') THEN
  UPDATE kiosk_ops.kiosks SET warehouse_state=CASE WHEN OLD.status='AWAITING_PAYMENT' THEN 'STOCK' ELSE 'INSPECTION' END
  WHERE id=NEW.assigned_kiosk_id AND seller_id IS NULL AND warehouse_state='RESERVED'
   AND NOT EXISTS(SELECT FROM kiosk_ops.kiosk_applications a WHERE a.assigned_kiosk_id=NEW.assigned_kiosk_id AND a.id<>NEW.id
     AND a.status IN ('AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED','INSTALLING','AWAITING_HANDOVER','ACTIVE'));
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER rental_progress AFTER UPDATE OF status ON kiosk_ops.kiosk_applications FOR EACH ROW
 WHEN (OLD.status<>NEW.status) EXECUTE FUNCTION flow.rental_progress();

CREATE FUNCTION flow.expire_rentals() RETURNS void LANGUAGE plpgsql AS $$
DECLARE item record;
BEGIN
 FOR item IN SELECT a.id,a.payment_id FROM kiosk_ops.kiosk_applications a
 JOIN kiosk_ops.rental_requests r ON r.application_id=a.id JOIN payment.payments p ON p.id=a.payment_id
 WHERE a.status='AWAITING_PAYMENT' AND r.deadline<=clock_timestamp() AND p.status='PENDING'
 FOR UPDATE OF p,a SKIP LOCKED LOOP
  UPDATE kiosk_ops.rental_requests SET state='EXPIRED' WHERE application_id=item.id;
  UPDATE kiosk_ops.kiosk_applications SET status='CANCELLED',review_note='Hết thời gian giữ tủ',updated_at=now() WHERE id=item.id;
  UPDATE payment.payments SET status='CANCELLED',updated_at=now() WHERE id=item.payment_id;
  PERFORM flow.audit(flow.sys_user(),'RENTAL_EXPIRED','kiosk_applications',item.id);
 END LOOP;
END $$;

CREATE FUNCTION flow.rental_release_flag() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF OLD.status='AWAITING_PAYMENT' AND NEW.status='CANCELLED' AND EXISTS(
 SELECT FROM kiosk_ops.rental_requests WHERE application_id=NEW.id) THEN NEW.released_before_payment:=true; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER rental_release_flag BEFORE UPDATE OF status ON kiosk_ops.kiosk_applications
 FOR EACH ROW EXECUTE FUNCTION flow.rental_release_flag();

-- Guard against a webhook arriving between the deadline and the minute job.
CREATE FUNCTION flow.rental_payment_cutoff() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 UPDATE kiosk_ops.kiosk_applications a SET status='CANCELLED',review_note='Hết thời gian giữ tủ',updated_at=now()
 FROM kiosk_ops.rental_requests r WHERE r.application_id=a.id AND a.payment_id=NEW.id
 AND r.deadline<=clock_timestamp() AND a.status='AWAITING_PAYMENT';
 IF FOUND THEN
  UPDATE kiosk_ops.rental_requests SET state='EXPIRED' WHERE application_id IN
    (SELECT id FROM kiosk_ops.kiosk_applications WHERE payment_id=NEW.id);
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER rental_cutoff BEFORE UPDATE OF status ON payment.payments FOR EACH ROW
 WHEN (NEW.purpose='KIOSK_APPLICATION' AND NEW.kind='CHARGE' AND NEW.status='SUCCEEDED' AND OLD.status='PENDING')
 EXECUTE FUNCTION flow.rental_payment_cutoff();

-- Reject stale clients which still submit a physical device instead of a type.
CREATE FUNCTION flow.require_rental_review() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF EXISTS(SELECT FROM kiosk_ops.rental_types) AND
   NOT EXISTS(SELECT FROM kiosk_ops.kiosks WHERE id=NEW.assigned_kiosk_id AND warehouse_state='RESERVED'
     AND rental_type_id IS NOT NULL AND id::text=current_setting('florabot.approved_unit',true)) THEN
   RAISE EXCEPTION 'Vui lòng cập nhật ứng dụng và đăng ký theo loại tủ.';
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER rental_review BEFORE INSERT ON kiosk_ops.kiosk_applications FOR EACH ROW
 WHEN (NEW.status='AWAITING_PAYMENT') EXECUTE FUNCTION flow.require_rental_review();

CREATE OR REPLACE FUNCTION flow.request_kiosk_renewal(p_actor uuid, p_kiosk uuid)
RETURNS uuid LANGUAGE plpgsql AS $$
DECLARE
  v_now timestamptz := public.app_now();
  v_seller uuid;
  v_latest identity.subscriptions;
  v_price bigint;
  v_slots int;
  v_amount numeric;
  v_from timestamptz;
  v_to timestamptz;
  v_sub uuid := public.uuid_v7();
  v_payment uuid := public.uuid_v7();
BEGIN
  SELECT u.seller_id INTO v_seller FROM identity.users u
  JOIN identity.sellers s ON s.id=u.seller_id
  WHERE u.id=p_actor AND u.role='SELLER' AND u.status='ACTIVE'
    AND s.status IN ('ACTIVE','PAST_DUE') FOR SHARE OF u,s;
  IF v_seller IS NULL THEN RAISE EXCEPTION 'Seller not eligible for renewal' USING ERRCODE='42501'; END IF;

  PERFORM 1 FROM kiosk_ops.kiosks k WHERE k.id=p_kiosk AND k.seller_id=v_seller
    AND k.status<>'DISABLED' FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Kiosk does not belong to Seller' USING ERRCODE='42501'; END IF;
  IF EXISTS (SELECT 1 FROM identity.subscriptions WHERE kiosk_id=p_kiosk AND status='PENDING_PAYMENT') THEN
    RAISE EXCEPTION 'Renewal is already awaiting payment' USING ERRCODE='23505';
  END IF;
  SELECT * INTO v_latest FROM identity.subscriptions
    WHERE kiosk_id=p_kiosk AND seller_id=v_seller AND status IN ('ACTIVE','EXPIRED')
    ORDER BY coalesce(period_to_ts,period_to::timestamp AT TIME ZONE 'UTC') DESC, id DESC LIMIT 1;
  IF NOT FOUND THEN RAISE EXCEPTION 'Kiosk has no previous lease' USING ERRCODE='22023'; END IF;

  SELECT annual_slot_price INTO v_price FROM kiosk_ops.kiosk_slot_pricing WHERE singleton FOR SHARE;
  IF (v_price IS NULL OR v_price<=0) AND NOT EXISTS(SELECT FROM kiosk_ops.kiosks WHERE id=p_kiosk AND rental_type_id IS NOT NULL) THEN
    RAISE EXCEPTION 'Current kiosk slot price is not configured' USING ERRCODE='55000';
  END IF;
  SELECT count(*) INTO v_slots FROM kiosk_ops.slots WHERE kiosk_id=p_kiosk;
  IF v_slots NOT BETWEEN 1 AND 50 THEN RAISE EXCEPTION 'Invalid kiosk slot count' USING ERRCODE='22023'; END IF;
  SELECT fee INTO v_amount FROM kiosk_ops.rental_types WHERE id=(SELECT rental_type_id FROM kiosk_ops.kiosks WHERE id=p_kiosk) FOR SHARE;
  IF FOUND THEN v_price:=NULL; ELSE v_amount:=v_price::numeric*v_slots; END IF;
  IF v_amount > 9007199254740991 THEN RAISE EXCEPTION 'Renewal amount too large' USING ERRCODE='22023'; END IF;

  v_from := greatest(v_now, coalesce(v_latest.period_to_ts,v_latest.period_to::timestamp AT TIME ZONE 'UTC'));
  v_to := v_from + interval '1 year';
  INSERT INTO identity.subscriptions
    (id,seller_id,kiosk_id,package_id,period_from,period_to,period_from_ts,period_to_ts,price,status,payment_id)
  VALUES (v_sub,v_seller,p_kiosk,v_latest.package_id,v_from::date,v_to::date,v_from,v_to,
          v_amount::bigint,'PENDING_PAYMENT',v_payment);
  INSERT INTO payment.payments
    (id,kind,purpose,subscription_id,gateway,idempotency_key,amount,status)
  VALUES (v_payment,'CHARGE','SUBSCRIPTION',v_sub,'PAYOS','kiosk-renewal-'||v_sub::text,
          v_amount::bigint,'PENDING');
  PERFORM flow.audit(p_actor,'KIOSK_RENEWAL_REQUESTED','subscriptions',v_sub,
    jsonb_build_object('kiosk_id',p_kiosk,'seller_id',v_seller,'slot_count',v_slots,
      'annual_slot_price',v_price,'amount',v_amount,'period_from',v_from,'period_to',v_to));
  RETURN v_sub;
END $$;

COMMIT;
