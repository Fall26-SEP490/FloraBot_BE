-- 2026-12-15 20:35 ICT. Apply after 20261215_seller_kiosk_personal_refunds.sql.
BEGIN;

-- A paid or pending order still needs space until it has a physical slot.
CREATE OR REPLACE FUNCTION flow.unloaded_preorders(p_kiosk uuid)
RETURNS integer LANGUAGE sql STABLE AS $$
  SELECT count(*)::integer
  FROM ordering.web_requests w JOIN ordering.orders o ON o.id=w.order_id
  WHERE w.kiosk_id=p_kiosk AND w.state='ORDERED'
    AND o.status IN ('AWAITING_PAYMENT','PAID','DISPENSING')
    AND NOT EXISTS (
      SELECT 1 FROM kiosk_ops.slots s WHERE s.kiosk_id=p_kiosk
        AND (s.hold_order_id=o.id OR s.bouquet_id IN (
          SELECT i.bouquet_id FROM ordering.order_items i WHERE i.order_id=o.id))
    )
$$;

-- A planned replacement already owns its empty slot. Count it only once.
CREATE OR REPLACE FUNCTION flow.free_delivery_slots(p_kiosk uuid, p_preorder_only boolean)
RETURNS integer LANGUAGE sql STABLE AS $$
  SELECT count(*)::integer FROM kiosk_ops.slots s
  JOIN kiosk_ops.kiosks k ON k.id=s.kiosk_id AND k.seller_id=s.current_seller_id
  WHERE s.kiosk_id=p_kiosk AND s.status='RENTED_EMPTY'
    AND (s.zone='PREORDER' OR (NOT p_preorder_only AND s.zone='WALK_IN'))
    AND s.bouquet_id IS NULL AND s.hold_order_id IS NULL AND s.hold_until IS NULL
    AND flow.slot_sellable(s.id,k.seller_id)
    AND (p_preorder_only OR EXISTS (SELECT FROM kiosk_ops.slot_sensor_capabilities c
      WHERE c.slot_id=s.id AND c.kiosk_id=k.id AND c.relay_channel=s.relay_channel AND c.enabled AND c.presence_verified))
    AND NOT EXISTS (SELECT FROM kiosk_ops.quality_replacements r
      WHERE r.slot_id=s.id AND r.state IN ('PLANNED','LOADED','READY'))
$$;

CREATE OR REPLACE FUNCTION flow.seller_layout(p_actor uuid,p_kiosk uuid)
RETURNS jsonb LANGUAGE plpgsql STABLE AS $$
DECLARE
  k kiosk_ops.kiosks;
  blocked text;
  result jsonb;
BEGIN
  SELECT * INTO k FROM kiosk_ops.kiosks WHERE id=p_kiosk;
  IF NOT EXISTS (SELECT FROM identity.users u JOIN identity.sellers shop ON shop.id=u.seller_id
    WHERE u.id=p_actor AND u.role='SELLER' AND u.status='ACTIVE'
      AND shop.id=k.seller_id AND shop.status='ACTIVE') THEN
    RAISE EXCEPTION 'Bạn không quản lý tủ này.' USING ERRCODE='42501';
  END IF;
  blocked := CASE
    WHEN flow.is_kiosk_terminating(k.id) THEN 'Tủ đang chấm dứt hợp đồng.'
    WHEN NOT flow.kiosk_package_valid(k.id) OR NOT EXISTS (
      SELECT FROM identity.subscriptions WHERE kiosk_id=k.id AND seller_id=k.seller_id AND status='ACTIVE'
    ) THEN 'Tủ chưa có hợp đồng thuê còn hiệu lực.'
    WHEN k.status<>'ONLINE' OR k.last_heartbeat_at IS NULL OR
      k.last_heartbeat_at NOT BETWEEN statement_timestamp()-make_interval(secs=>flow.cfg('heartbeat_offline_seconds'))
      AND statement_timestamp()+interval '5 seconds' THEN 'Tủ chưa trực tuyến. Hãy kiểm tra kết nối tủ.'
    WHEN EXISTS (SELECT FROM kiosk_ops.slot_layout_requests WHERE kiosk_id=k.id AND status IN ('PENDING','APPLYING'))
      THEN 'Tủ còn yêu cầu đổi ô cũ. Vui lòng đợi quản lý xử lý.'
  END;

  SELECT jsonb_build_object(
    'blocked',blocked,
    'waiting',flow.unloaded_preorders(k.id),
    'otherPreorder',EXISTS (SELECT FROM kiosk_ops.kiosks other
      JOIN kiosk_ops.slots os ON os.kiosk_id=other.id AND os.current_seller_id=k.seller_id
      WHERE other.seller_id=k.seller_id AND other.id<>k.id AND os.zone='PREORDER'
        AND other.status NOT IN ('DISABLED','MAINTENANCE') AND NOT flow.is_kiosk_terminating(other.id)
        AND flow.slot_sellable(os.id,k.seller_id) AND other.latitude IS NOT NULL
        AND other.longitude IS NOT NULL AND btrim(other.address)<>''),
    'slots',coalesce(jsonb_agg(jsonb_build_object(
      'id',s.id,'code',s.slot_code,'zone',s.zone,'version',s.row_version,
      'reason',CASE
        WHEN s.current_seller_id IS DISTINCT FROM k.seller_id OR NOT flow.slot_sellable(s.id,k.seller_id)
          OR s.zone IS NULL THEN 'Ô chưa được phân cho shop'
        WHEN s.hold_order_id IS NOT NULL OR s.hold_until IS NOT NULL OR s.status='HELD' THEN 'Đang giữ cho khách'
        WHEN s.status IN ('FAULT','LOCKED') THEN 'Đang khóa hoặc sửa chữa'
        WHEN s.bouquet_id IS NOT NULL OR s.status='STOCKED' THEN 'Chờ khách lấy hoặc thu hồi hoa'
        WHEN s.status<>'RENTED_EMPTY' THEN 'Ô chưa sẵn sàng'
        WHEN EXISTS (SELECT FROM kiosk_ops.slot_maintenance_sessions m WHERE m.slot_id=s.id AND m.stage NOT IN ('Completed','Recovered'))
          OR EXISTS (SELECT FROM kiosk_ops.preorder_loading_sessions l WHERE l.slot_id=s.id AND l.completed_bouquet_id IS NULL AND l.expires_at>now())
          OR EXISTS (SELECT FROM kiosk_ops.maintenance_access_challenges c WHERE c.slot_id=s.id AND c.consumed_at IS NULL AND c.expires_at>now())
          OR EXISTS (SELECT FROM kiosk_ops.technical_repair_access a WHERE a.slot_id=s.id AND a.revoked_at IS NULL AND a.expires_at>now())
          OR EXISTS (SELECT FROM kiosk_ops.unlock_tokens u WHERE u.slot_id=s.id AND (u.status='OPENED' OR
            (u.status IN ('ISSUED','SENT','ACKED') AND u.expires_at>now()))) THEN 'Đang thao tác trên ô'
        WHEN EXISTS (SELECT FROM kiosk_ops.quality_replacements r WHERE r.slot_id=s.id AND r.state IN ('PLANNED','LOADED','READY'))
          THEN 'Đang dành cho hoa đổi trả'
        WHEN EXISTS (SELECT FROM kiosk_ops.staff_tasks t WHERE t.kiosk_id=k.id AND t.status IN ('ASSIGNED','IN_PROGRESS','SUBMITTED')
          AND (EXISTS (SELECT FROM kiosk_ops.staff_inventory_tasks i WHERE i.task_id=t.id AND i.slot_id=s.id)
            OR EXISTS (SELECT FROM kiosk_ops.staff_preorder_tasks a WHERE a.task_id=t.id AND a.slot_id=s.id)))
          THEN 'Đã giao nhân viên'
        WHEN cap.enabled IS NOT TRUE OR cap.presence_verified IS NOT TRUE
          THEN 'Cần kỹ thuật viên xác nhận cảm biến hoa'
        WHEN p.states[s.relay_channel+1]=1 THEN 'Cảm biến báo có hoa'
        WHEN p.door_states[s.relay_channel+1]=0 THEN 'Cửa đang mở'
        WHEN cap.enabled AND (p.received_at IS NULL OR p.received_at<statement_timestamp()-interval '45 seconds'
          OR p.observed_at<extract(epoch FROM statement_timestamp()-interval '45 seconds')*1000
          OR p.states[s.relay_channel+1] IS DISTINCT FROM 0
          OR (cap.door_verified AND p.door_states[s.relay_channel+1] IS DISTINCT FROM 1))
          THEN 'Chờ cảm biến xác nhận ô trống'
      END) ORDER BY s.slot_code,s.id),'[]'::jsonb))
  INTO result FROM kiosk_ops.slots s
  LEFT JOIN kiosk_ops.flower_presence p ON p.kiosk_id=s.kiosk_id
  LEFT JOIN kiosk_ops.slot_sensor_capabilities cap ON cap.slot_id=s.id AND cap.kiosk_id=k.id AND cap.relay_channel=s.relay_channel
  WHERE s.kiosk_id=k.id;
  RETURN result || jsonb_build_object('revision',md5(result::text));
END $$;

CREATE OR REPLACE FUNCTION flow.apply_seller_layout(p_actor uuid,p_kiosk uuid,p_slots uuid[],p_zone text,p_revision text)
RETURNS uuid LANGUAGE plpgsql AS $$
DECLARE
  seller uuid;
  snapshot jsonb;
  change_id uuid;
  total integer;
  n_pre integer;
  codes text;
BEGIN
  IF p_zone IS NULL OR p_zone NOT IN ('WALK_IN','PREORDER') OR coalesce(cardinality(p_slots),0) NOT BETWEEN 1 AND 50 THEN
    RAISE EXCEPTION 'Chọn ô và loại ô hợp lệ.' USING ERRCODE='22023';
  END IF;
  SELECT seller_id INTO seller FROM kiosk_ops.kiosks WHERE id=p_kiosk FOR UPDATE;
  PERFORM 1 FROM identity.sellers WHERE id=seller FOR UPDATE;
  PERFORM 1 FROM kiosk_ops.slots WHERE kiosk_id=p_kiosk ORDER BY id FOR UPDATE;
  snapshot:=flow.seller_layout(p_actor,p_kiosk);
  IF snapshot->>'blocked' IS NOT NULL THEN RAISE EXCEPTION '%',snapshot->>'blocked'; END IF;
  IF p_revision IS DISTINCT FROM snapshot->>'revision' THEN
    RAISE EXCEPTION 'Tủ hoặc số đơn đã thay đổi. Vui lòng chọn lại ô.';
  END IF;
  SELECT string_agg(x->>'code',', ' ORDER BY x->>'code') INTO codes
  FROM jsonb_array_elements(snapshot->'slots') x WHERE (x->>'id')::uuid=ANY(p_slots)
    AND x->>'reason' IS NULL AND x->>'zone'<>p_zone
  HAVING count(*)=cardinality(p_slots);
  IF codes IS NULL THEN RAISE EXCEPTION 'Có ô không hợp lệ hoặc đang được sử dụng.'; END IF;
  SELECT count(*),count(*) FILTER (WHERE CASE WHEN id=ANY(p_slots) THEN p_zone ELSE zone END='PREORDER')
    INTO total,n_pre FROM kiosk_ops.slots WHERE kiosk_id=p_kiosk;
  INSERT INTO kiosk_ops.slot_layout_requests(kiosk_id,seller_id,requested_by,walk_in_slots,preorder_slots,reason,status)
    VALUES(p_kiosk,seller,p_actor,total-n_pre,n_pre,
      left('Chủ shop chuyển sang '||CASE p_zone WHEN 'PREORDER' THEN 'đặt trước' ELSE 'bán tại chỗ' END||' · '||codes,500),'APPLYING')
    RETURNING id INTO change_id;
  PERFORM set_config('florabot.slot_layout_request',change_id::text,true);
  UPDATE kiosk_ops.slots SET zone=p_zone,row_version=row_version+1,updated_at=public.app_now()
    WHERE kiosk_id=p_kiosk AND id=ANY(p_slots);
  PERFORM set_config('florabot.slot_layout_request','',true);
  UPDATE kiosk_ops.slot_layout_requests SET status='APPROVED',reviewed_at=public.app_now() WHERE id=change_id;
  PERFORM flow.audit(p_actor,'SELLER_SLOT_ZONE_CHANGED','slot_layout_requests',change_id,
    jsonb_build_object('kiosk',p_kiosk,'slot_ids',p_slots,'to',p_zone,'from',
      CASE p_zone WHEN 'PREORDER' THEN 'WALK_IN' ELSE 'PREORDER' END,'unloaded',snapshot->'waiting'));
  RETURN change_id;
END $$;

CREATE OR REPLACE FUNCTION flow.get_kiosk_preorder_availability(
  p_kiosk uuid
) RETURNS TABLE (
  kiosk_id uuid,
  kiosk_code text,
  kiosk_name text,
  is_available boolean,
  total_capacity integer,
  occupied_count integer,
  available_capacity integer,
  status_code text
) LANGUAGE plpgsql STABLE AS $$
DECLARE
  k kiosk_ops.kiosks%ROWTYPE;
  v_has_active_lease boolean;
  v_is_terminating boolean := false;
  v_capacity integer := 0;
  v_total_occupied integer := 0;
  v_avail integer := 0;
BEGIN
  SELECT * INTO k FROM kiosk_ops.kiosks WHERE id = p_kiosk;
  IF NOT FOUND THEN
    RETURN QUERY SELECT p_kiosk, NULL::text, NULL::text, false, 0::integer, 0::integer, 0::integer, 'KIOSK_NOT_FOUND'::text;
    RETURN;
  END IF;

  IF k.status IN ('DISABLED', 'MAINTENANCE') THEN
    RETURN QUERY SELECT k.id, k.code::text, k.name::text, false, 0::integer, 0::integer, 0::integer, 'KIOSK_UNAVAILABLE'::text;
    RETURN;
  END IF;

  IF length(btrim(coalesce(k.address, ''))) = 0 OR k.latitude IS NULL OR k.longitude IS NULL THEN
    RETURN QUERY SELECT k.id, k.code::text, k.name::text, false, 0::integer, 0::integer, 0::integer, 'KIOSK_LOCATION_INCOMPLETE'::text;
    RETURN;
  END IF;

  IF k.seller_id IS NULL THEN
    RETURN QUERY SELECT k.id, k.code::text, k.name::text, false, 0::integer, 0::integer, 0::integer, 'NO_ACTIVE_LEASE'::text;
    RETURN;
  END IF;

  v_has_active_lease := flow.kiosk_package_valid(k.id);
  IF NOT v_has_active_lease THEN
    RETURN QUERY SELECT k.id, k.code::text, k.name::text, false, 0::integer, 0::integer, 0::integer, 'NO_ACTIVE_LEASE'::text;
    RETURN;
  END IF;

  v_is_terminating := flow.is_kiosk_terminating(k.id);

  IF v_is_terminating THEN
    RETURN QUERY SELECT k.id, k.code::text, k.name::text, false, 0::integer, 0::integer, 0::integer, 'KIOSK_TERMINATING'::text;
    RETURN;
  END IF;

  -- Count total valid PREORDER slots for this kiosk (status not locked or faulty)
  SELECT count(*)::integer INTO v_capacity
  FROM kiosk_ops.slots capacity_slot
  WHERE capacity_slot.kiosk_id = k.id
    AND capacity_slot.current_seller_id = k.seller_id
    AND capacity_slot.zone = 'PREORDER'
    AND capacity_slot.status NOT IN ('FAULT', 'LOCKED');

  IF v_capacity = 0 THEN
    RETURN QUERY SELECT k.id, k.code::text, k.name::text, false, 0::integer, 0::integer, 0::integer, 'NO_PREORDER_SLOTS'::text;
    RETURN;
  END IF;

  v_total_occupied := v_capacity - flow.free_delivery_slots(k.id,true) + flow.unloaded_preorders(k.id);
  v_avail := greatest(0::integer, (v_capacity - v_total_occupied)::integer);

  IF v_avail > 0 THEN
    RETURN QUERY SELECT k.id, k.code::text, k.name::text, true, v_capacity::integer, v_total_occupied::integer, v_avail::integer, 'AVAILABLE'::text;
  ELSE
    RETURN QUERY SELECT k.id, k.code::text, k.name::text, false, v_capacity::integer, v_total_occupied::integer, 0::integer, 'CAPACITY_EXHAUSTED'::text;
  END IF;
END;
$$;


-- Serialize new demand and stock loads with web_accept and layout changes.
CREATE OR REPLACE FUNCTION flow.guard_preorder_capacity() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  PERFORM 1 FROM kiosk_ops.kiosks WHERE id=NEW.kiosk_id AND seller_id=NEW.seller_id FOR UPDATE NOWAIT;
  IF NOT FOUND OR NOT EXISTS (SELECT FROM flow.get_kiosk_preorder_availability(NEW.kiosk_id) a WHERE a.is_available) THEN
    RAISE EXCEPTION 'Tủ đã hết chỗ nhận hoa đặt trước. Vui lòng chọn tủ khác.';
  END IF;
  RETURN NEW;
EXCEPTION WHEN lock_not_available THEN
  RAISE EXCEPTION 'Tủ đang được cập nhật. Vui lòng thử lại.';
END $$;
DROP TRIGGER IF EXISTS check_new_preorder_capacity ON ordering.web_requests;
CREATE TRIGGER check_new_preorder_capacity BEFORE INSERT OR UPDATE OF state ON ordering.web_requests
  FOR EACH ROW WHEN (NEW.kind='CUSTOM' AND NEW.state IN ('REQUESTED','QUOTED','ORDERED'))
  EXECUTE FUNCTION flow.guard_preorder_capacity();

CREATE OR REPLACE FUNCTION flow.protect_delivery_space() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
  target uuid;
BEGIN
  IF TG_TABLE_NAME='quality_replacements' THEN
    SELECT kiosk_id INTO target FROM kiosk_ops.slots WHERE id=NEW.slot_id FOR UPDATE;
  ELSE
    target:=NEW.kiosk_id;
  END IF;
  PERFORM 1 FROM kiosk_ops.kiosks WHERE id=target FOR UPDATE NOWAIT;
  IF flow.free_delivery_slots(target,false)<flow.unloaded_preorders(target) THEN
    RAISE EXCEPTION 'Cần giữ ô trống cho đơn đặt trước đã nhận. Hãy đổi ô để nạp đơn trước.' USING ERRCODE='P0001';
  END IF;
  RETURN NEW;
END $$;

DROP TRIGGER IF EXISTS reserve_walkin_space ON kiosk_ops.slots;
CREATE TRIGGER reserve_walkin_space AFTER UPDATE OF status, bouquet_id ON kiosk_ops.slots
  FOR EACH ROW WHEN (OLD.zone='WALK_IN' AND OLD.status='RENTED_EMPTY'
    AND (NEW.status IN ('LOCKED','STOCKED') OR NEW.bouquet_id IS NOT NULL))
  EXECUTE FUNCTION flow.protect_delivery_space();
DROP TRIGGER IF EXISTS reserve_quality_space ON kiosk_ops.quality_replacements;
CREATE TRIGGER reserve_quality_space AFTER INSERT OR UPDATE OF slot_id,state ON kiosk_ops.quality_replacements
  FOR EACH ROW WHEN (NEW.state='PLANNED') EXECUTE FUNCTION flow.protect_delivery_space();

COMMIT;
