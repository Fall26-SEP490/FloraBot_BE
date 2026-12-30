BEGIN;
CREATE TABLE kiosk_ops.management_areas(
 id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
 name text NOT NULL CHECK(length(trim(name)) BETWEEN 2 AND 100),
 manager_id uuid REFERENCES identity.users, updated_at timestamptz NOT NULL DEFAULT now());
CREATE UNIQUE INDEX management_area_name ON kiosk_ops.management_areas(lower(trim(name)));
CREATE TABLE kiosk_ops.area_technicians(
 area_id uuid REFERENCES kiosk_ops.management_areas, technician_id uuid REFERENCES identity.users,
 PRIMARY KEY(area_id,technician_id));
ALTER TABLE kiosk_ops.kiosks ADD COLUMN area_id uuid REFERENCES kiosk_ops.management_areas;
ALTER TABLE kiosk_ops.rental_requests ADD COLUMN area_id uuid REFERENCES kiosk_ops.management_areas;
ALTER TABLE kiosk_ops.kiosk_applications ADD COLUMN legacy_area_id uuid REFERENCES kiosk_ops.management_areas;
CREATE INDEX kiosk_area_stock ON kiosk_ops.kiosks(area_id,rental_type_id,warehouse_state);
CREATE INDEX request_area_state ON kiosk_ops.rental_requests(area_id,state);
CREATE TABLE kiosk_ops.kiosk_transfers(
 id uuid PRIMARY KEY DEFAULT gen_random_uuid(), kiosk_id uuid NOT NULL, actor uuid NOT NULL,
 old_area uuid, new_area uuid NOT NULL, created_at timestamptz NOT NULL DEFAULT now());

-- Keep existing records readable while Admin maps inventory. No inferred districts.
CREATE FUNCTION flow.area_applications(person uuid) RETURNS SETOF uuid LANGUAGE sql STABLE AS $$
 SELECT a.id FROM kiosk_ops.kiosk_applications a
 LEFT JOIN kiosk_ops.rental_requests r ON r.application_id=a.id
 LEFT JOIN kiosk_ops.management_areas z ON z.id=coalesce(r.area_id,a.legacy_area_id)
 LEFT JOIN kiosk_ops.manager_kiosks m ON m.kiosk_id=a.assigned_kiosk_id
 WHERE CASE WHEN z.id IS NOT NULL THEN z.manager_id=person
            WHEN a.assigned_kiosk_id IS NOT NULL THEN m.manager_id=person
            ELSE NOT EXISTS(SELECT FROM kiosk_ops.management_areas) END
$$;

CREATE FUNCTION flow.area_board(actor uuid) RETURNS jsonb LANGUAGE plpgsql STABLE AS $$
DECLARE v_role text; base jsonb; areas jsonb; units jsonb; requests jsonb; staff jsonb;
BEGIN
 SELECT role INTO STRICT v_role FROM identity.users WHERE id=actor AND status='ACTIVE';
 base:=flow.rental_board(actor);
 SELECT coalesce(jsonb_agg(jsonb_build_object('id',a.id,'name',a.name,
 'managerId',CASE WHEN v_role='ADMIN' THEN a.manager_id END,
 'technicians',CASE WHEN v_role='ADMIN' THEN ARRAY(SELECT technician_id FROM kiosk_ops.area_technicians WHERE area_id=a.id) END,
 'stock',coalesce((SELECT jsonb_object_agg(type_id,n) FROM (
 SELECT k.rental_type_id type_id,count(*) n FROM kiosk_ops.kiosks k JOIN flow.rental_stock s ON s.id=k.id
 WHERE k.area_id=a.id AND s.state='STOCK' AND k.rental_type_id IS NOT NULL GROUP BY k.rental_type_id) counts),'{}'))
 ORDER BY a.name),'[]') INTO areas FROM kiosk_ops.management_areas a
 WHERE v_role='ADMIN' OR (v_role='OPERATIONS_MANAGER' AND a.manager_id=actor)
 OR (v_role IN ('CUSTOMER','SELLER') AND EXISTS(SELECT FROM identity.users WHERE id=a.manager_id AND status='ACTIVE' AND role='OPERATIONS_MANAGER'));
 IF v_role='ADMIN' THEN
 SELECT coalesce(jsonb_agg(jsonb_build_object('id',id,'name',full_name,'role',role) ORDER BY full_name),'[]')
 INTO staff FROM identity.users WHERE status='ACTIVE' AND role IN ('OPERATIONS_MANAGER','TECHNICIAN');
 END IF;
 SELECT coalesce(jsonb_agg(x||jsonb_build_object('areaId',k.area_id) ORDER BY pos),'[]') INTO units
 FROM jsonb_array_elements(base->'units') WITH ORDINALITY e(x,pos) JOIN kiosk_ops.kiosks k ON k.id=(x->>'id')::uuid
 WHERE v_role<>'OPERATIONS_MANAGER' OR EXISTS(SELECT FROM kiosk_ops.manager_kiosks m WHERE m.kiosk_id=k.id AND m.manager_id=actor);
 IF v_role='ADMIN' THEN
  units:=units||coalesce((SELECT jsonb_agg(jsonb_build_object('id',k.id,'code',k.code,'name',k.name,
   'areaId',k.area_id,'state','LEGACY','typeId','')) FROM kiosk_ops.kiosks k WHERE k.rental_type_id IS NULL),'[]');
 END IF;
 SELECT coalesce(jsonb_agg(x||jsonb_build_object('areaId',r.area_id) ORDER BY pos),'[]') INTO requests
 FROM jsonb_array_elements(base->'requests') WITH ORDINALITY e(x,pos) JOIN kiosk_ops.rental_requests r ON r.id=(x->>'id')::uuid
 WHERE v_role<>'OPERATIONS_MANAGER' OR EXISTS(SELECT FROM kiosk_ops.management_areas a WHERE a.id=r.area_id AND a.manager_id=actor)
 OR (r.area_id IS NULL AND NOT EXISTS(SELECT FROM kiosk_ops.management_areas));
 RETURN base||jsonb_build_object('unrouted',CASE WHEN v_role='ADMIN' THEN coalesce((
 SELECT jsonb_agg(jsonb_build_object('id',a.id,'shop',a.shop_name,'address',a.installation_address))
 FROM kiosk_ops.kiosk_applications a WHERE a.legacy_area_id IS NULL AND a.assigned_kiosk_id IS NULL
 AND a.status IN ('AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED','INSTALLING','AWAITING_HANDOVER','REFUND_PENDING')
 AND NOT EXISTS(SELECT FROM kiosk_ops.rental_requests r WHERE r.application_id=a.id AND r.area_id IS NOT NULL)
 ),'[]') ELSE '[]'::jsonb END,'regional',EXISTS(SELECT FROM kiosk_ops.management_areas),'areas',areas,'staff',staff,'units',units,'requests',requests,
 'types',coalesce((SELECT jsonb_agg(t||jsonb_build_object('available',
 (SELECT count(*) FROM jsonb_array_elements(units) z WHERE z->>'typeId'=t->>'id' AND z->>'state'='STOCK')) ORDER BY n)
 FROM jsonb_array_elements(base->'types') WITH ORDINALITY e(t,n) WHERE v_role='OPERATIONS_MANAGER'),base->'types'));
END $$;

CREATE FUNCTION flow.area_action(actor uuid,b jsonb) RETURNS uuid LANGUAGE plpgsql AS $$
DECLARE op text:=b->>'action'; target uuid:=nullif(b->>'id','')::uuid;
 area uuid:=nullif(b->>'areaId','')::uuid; mgr uuid; prev uuid; result uuid; person uuid; v_role text;
BEGIN
 SELECT role INTO STRICT v_role FROM identity.users WHERE id=actor AND status='ACTIVE' FOR SHARE;
 IF op IN ('area','transfer','route','legacy') THEN
  IF v_role<>'ADMIN' THEN RAISE insufficient_privilege; END IF;
  IF op='area' THEN
   mgr:=nullif(b->>'managerId','')::uuid;
   IF mgr IS NOT NULL AND NOT EXISTS(SELECT FROM identity.users WHERE id=mgr AND status='ACTIVE' AND role='OPERATIONS_MANAGER' FOR SHARE)
    THEN RAISE insufficient_privilege; END IF;
   IF target IS NULL THEN
    INSERT INTO kiosk_ops.management_areas(name,manager_id) VALUES(trim(b->>'name'),mgr) RETURNING id INTO area;
   ELSE
    area:=target;
    SELECT manager_id INTO STRICT prev FROM kiosk_ops.management_areas WHERE id=area FOR UPDATE;
    IF prev IS DISTINCT FROM nullif(b->>'previousManagerId','')::uuid THEN RAISE EXCEPTION 'Phân công đã thay đổi. Hãy tải lại.'; END IF;
    IF prev IS NOT NULL AND mgr IS NULL THEN RAISE EXCEPTION 'Hãy chọn quản lý thay thế.'; END IF;
    UPDATE kiosk_ops.management_areas SET manager_id=mgr,updated_at=now() WHERE id=area;
   END IF;
   DELETE FROM kiosk_ops.area_technicians WHERE area_id=area;
   FOR person IN SELECT value::uuid FROM jsonb_array_elements_text(b->'technicians') LOOP
    IF NOT EXISTS(SELECT FROM identity.users WHERE id=person AND status='ACTIVE' AND role='TECHNICIAN' FOR SHARE)
     THEN RAISE insufficient_privilege; END IF;
    INSERT INTO kiosk_ops.area_technicians VALUES(area,person);
   END LOOP;
   result:=area;
  ELSE
   SELECT manager_id INTO STRICT mgr FROM kiosk_ops.management_areas WHERE id=area FOR UPDATE;
   IF mgr IS NULL THEN RAISE EXCEPTION 'Chọn khu vực có quản lý.'; END IF;
   IF op='legacy' THEN
    UPDATE kiosk_ops.kiosk_applications a SET legacy_area_id=area WHERE id=target AND assigned_kiosk_id IS NULL AND legacy_area_id IS NULL
    AND a.status IN ('AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED','INSTALLING','AWAITING_HANDOVER','REFUND_PENDING')
    AND NOT EXISTS(SELECT FROM kiosk_ops.rental_requests r WHERE r.application_id=a.id AND r.area_id IS NOT NULL)
    RETURNING id INTO STRICT result;
   ELSIF op='route' THEN
    UPDATE kiosk_ops.rental_requests SET area_id=area WHERE id=target AND area_id IS NULL AND state='WAITING' RETURNING id INTO STRICT result;
   ELSE
    SELECT area_id INTO STRICT prev FROM kiosk_ops.kiosks WHERE id=target FOR UPDATE;
    IF prev IS NOT NULL AND EXISTS(SELECT FROM kiosk_ops.staff_tasks WHERE kiosk_id=target AND status IN ('ASSIGNED','IN_PROGRESS','SUBMITTED'))
     THEN RAISE EXCEPTION 'Hãy hoàn tất công việc tại tủ trước khi điều chuyển.'; END IF;
    IF prev IS NOT NULL AND NOT EXISTS(SELECT FROM flow.rental_stock WHERE id=target AND state='STOCK')
     THEN RAISE EXCEPTION 'Chỉ điều chuyển tủ đang sẵn sàng trong kho.'; END IF;
    UPDATE kiosk_ops.kiosks SET area_id=area WHERE id=target RETURNING id INTO result;
    INSERT INTO kiosk_ops.kiosk_transfers(kiosk_id,actor,old_area,new_area) VALUES(target,actor,prev,area);
   END IF;
  END IF;
  IF mgr IS NOT NULL AND op IN ('area','transfer') THEN
   INSERT INTO kiosk_ops.manager_kiosks(manager_id,kiosk_id)
    SELECT mgr,id FROM kiosk_ops.kiosks WHERE area_id=area AND (op='area' OR id=target)
    ON CONFLICT(kiosk_id) DO UPDATE SET manager_id=excluded.manager_id;
  END IF;
  PERFORM flow.audit(actor,'AREA_'||upper(op),'management_areas',area,jsonb_build_object('target',result,'manager',mgr,'previous',prev));
  RETURN result;
 END IF;
 IF op='type' AND v_role<>'ADMIN' OR op='add' THEN RAISE insufficient_privilege; END IF;
 IF op='request' AND EXISTS(SELECT FROM kiosk_ops.management_areas) THEN
  IF NOT EXISTS(SELECT FROM kiosk_ops.management_areas a JOIN identity.users u ON u.id=a.manager_id
    WHERE a.id=area AND u.status='ACTIVE' AND u.role='OPERATIONS_MANAGER' FOR SHARE OF a,u)
    THEN RAISE EXCEPTION 'Vui lòng chọn khu vực có quản lý.'; END IF;
  IF NOT EXISTS(SELECT FROM flow.rental_stock s JOIN kiosk_ops.kiosks k ON s.id=k.id
    WHERE k.area_id=area AND k.rental_type_id=target AND s.state='STOCK') THEN RAISE EXCEPTION 'Khu vực này đã hết loại tủ bạn chọn.'; END IF;
 ELSIF op IN ('approve','reject') THEN
  SELECT area_id INTO STRICT area FROM kiosk_ops.rental_requests WHERE id=target FOR UPDATE;
  IF (area IS NOT NULL OR EXISTS(SELECT FROM kiosk_ops.management_areas)) AND NOT EXISTS(
   SELECT FROM kiosk_ops.management_areas WHERE id=area AND manager_id=actor FOR SHARE) THEN RAISE insufficient_privilege; END IF;
  IF op='approve' AND NOT EXISTS(SELECT FROM kiosk_ops.kiosks WHERE id=(b->>'unit')::uuid AND area_id IS NOT DISTINCT FROM area FOR UPDATE)
    THEN RAISE insufficient_privilege; END IF;
 ELSIF op NOT IN ('type','cancel','rename','request') OR op IS NULL THEN
  IF NOT EXISTS(SELECT FROM kiosk_ops.manager_kiosks WHERE manager_id=actor AND kiosk_id=target FOR SHARE) THEN RAISE insufficient_privilege; END IF;
 END IF;
 result:=flow.rental_action(actor,b);
 IF op='request' THEN UPDATE kiosk_ops.rental_requests SET area_id=area WHERE id=result; END IF;
 RETURN result;
END $$;

CREATE FUNCTION flow.area_stock(person uuid,kind uuid,n integer,area uuid) RETURNS uuid[] LANGUAGE plpgsql AS $$
DECLARE ids uuid[]; owner_id uuid;
BEGIN
 SELECT a.manager_id INTO owner_id FROM kiosk_ops.management_areas a JOIN identity.users u ON u.id=person
 WHERE a.id=area AND u.status='ACTIVE' AND (u.role='ADMIN' OR (u.role='OPERATIONS_MANAGER' AND a.manager_id=person)) FOR SHARE OF a,u;
 IF owner_id IS NULL THEN RAISE EXCEPTION 'Chọn kho thuộc khu vực bạn phụ trách.'; END IF;
 IF NOT EXISTS(SELECT FROM kiosk_ops.rental_types WHERE id=kind AND enabled FOR SHARE)
 THEN RAISE EXCEPTION 'Loại tủ đã ngừng cho thuê.'; END IF;
 ids:=flow.create_manager_rental_stock(owner_id,kind,n);
 PERFORM flow.audit(person,'AREA_STOCK','management_areas',area,jsonb_build_object('units',ids,'manager',owner_id));
 UPDATE kiosk_ops.kiosks SET area_id=area WHERE id=ANY(ids);
 RETURN ids;
END $$;

CREATE FUNCTION flow.guard_area_assignment() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE area uuid; tech uuid; unit uuid;
BEGIN
 IF TG_TABLE_NAME='manager_kiosks' THEN
  IF EXISTS(SELECT FROM kiosk_ops.kiosks k JOIN kiosk_ops.management_areas a ON a.id=k.area_id
   WHERE k.id=NEW.kiosk_id AND a.manager_id IS DISTINCT FROM NEW.manager_id)
   THEN RAISE EXCEPTION 'Hãy chuyển quản lý tại mục Khu vực.'; END IF;
  RETURN NEW;
 ELSIF TG_TABLE_NAME='staff_tasks' THEN
  tech:=NEW.assignee_id; unit:=NEW.kiosk_id;
  IF NOT EXISTS(SELECT FROM identity.users WHERE id=tech AND role='TECHNICIAN') THEN RETURN NEW; END IF;
 ELSE
  tech:=NEW.assigned_technician_id; unit:=NEW.assigned_kiosk_id;
 END IF;
 IF unit IS NULL THEN RETURN NEW; END IF;
 SELECT area_id INTO area FROM kiosk_ops.kiosks WHERE id=unit;
 IF TG_TABLE_NAME='kiosk_applications' THEN
  IF NEW.legacy_area_id IS NOT NULL AND NEW.legacy_area_id IS DISTINCT FROM area
   THEN RAISE EXCEPTION 'Hồ sơ và tủ phải cùng khu vực.'; END IF;
 END IF;
 IF tech IS NULL THEN RETURN NEW; END IF;
 IF area IS NOT NULL AND NOT EXISTS(SELECT FROM kiosk_ops.area_technicians WHERE technician_id=tech AND area_id=area)
 THEN RAISE EXCEPTION 'Kỹ thuật viên chưa được phân công khu vực này.'; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER area_manager BEFORE INSERT OR UPDATE ON kiosk_ops.manager_kiosks FOR EACH ROW EXECUTE FUNCTION flow.guard_area_assignment();
CREATE TRIGGER area_install BEFORE INSERT OR UPDATE OF assigned_technician_id,assigned_kiosk_id ON kiosk_ops.kiosk_applications FOR EACH ROW EXECUTE FUNCTION flow.guard_area_assignment();
CREATE TRIGGER area_task BEFORE INSERT OR UPDATE OF assignee_id,kiosk_id ON kiosk_ops.staff_tasks FOR EACH ROW EXECUTE FUNCTION flow.guard_area_assignment();
COMMIT;
