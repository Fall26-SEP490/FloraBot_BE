-- Accept start-only installation appointments and preserve existing interval schedules.
BEGIN;

CREATE OR REPLACE FUNCTION flow.kiosk_application_schedule(
  p_app_id uuid, p_actor uuid, p_tech_id uuid, p_kiosk_id uuid,
  p_scheduled_date date, p_time_window text, p_now timestamptz DEFAULT NULL
) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
  v_now timestamptz := flow.tick(p_now);
  app kiosk_ops.kiosk_applications;
  u identity.users;
  k kiosk_ops.kiosks;
  v_w_count integer;
  v_p_count integer;
  v_total_slots integer;
  v_start_time time;
  v_end_time time;
  v_time_window text;
BEGIN
  PERFORM flow.require_operations_manager(p_actor);
  SELECT * INTO app FROM kiosk_ops.kiosk_applications WHERE id = p_app_id FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Đơn đăng ký % không tồn tại', p_app_id; END IF;
  IF app.status NOT IN ('CONFIRMED', 'SCHEDULED') THEN
    RAISE EXCEPTION 'Chỉ lên lịch cho đơn đã xác nhận (CONFIRMED) hoặc đang đổi lịch (SCHEDULED)' USING ERRCODE = 'P0001';
  END IF;
  IF p_time_window IS NULL OR btrim(p_time_window) !~ '^([01][0-9]|2[0-3]):[0-5][0-9](\s*-\s*([01][0-9]|2[0-3]):[0-5][0-9])?$' THEN
    RAISE EXCEPTION 'Giờ bắt đầu phải có định dạng HH:mm' USING ERRCODE = '22023';
  END IF;
  v_start_time := btrim(split_part(p_time_window, '-', 1))::time;
  v_end_time := NULLIF(btrim(split_part(p_time_window, '-', 2)), '')::time;
  IF v_end_time IS NOT NULL AND v_start_time >= v_end_time THEN
    RAISE EXCEPTION 'Khung giờ không hợp lệ (giờ kết thúc phải sau giờ bắt đầu)' USING ERRCODE = '22023';
  END IF;
  IF p_scheduled_date IS NULL OR (p_scheduled_date + v_start_time) < (v_now AT TIME ZONE 'Asia/Ho_Chi_Minh') THEN
    RAISE EXCEPTION 'Chọn giờ bắt đầu lắp đặt từ thời điểm hiện tại trở đi' USING ERRCODE = '22023';
  END IF;
  v_time_window := to_char(v_start_time, 'HH24:MI');
  IF v_end_time IS NOT NULL THEN
    v_time_window := v_time_window || ' - ' || to_char(v_end_time, 'HH24:MI');
  END IF;

  PERFORM pg_advisory_xact_lock(hashtextextended('tech-schedule:' || p_tech_id::text, 0));
  SELECT * INTO u FROM identity.users WHERE id = p_tech_id FOR UPDATE;
  IF NOT FOUND OR u.role <> 'TECHNICIAN' OR u.status <> 'ACTIVE' THEN
    RAISE EXCEPTION 'Kỹ thuật viên không tồn tại hoặc không ở trạng thái hoạt động' USING ERRCODE = 'P0001';
  END IF;
  IF EXISTS (
    SELECT 1 FROM kiosk_ops.kiosk_applications
    WHERE assigned_technician_id = p_tech_id AND scheduled_date = p_scheduled_date
      AND status IN ('SCHEDULED', 'INSTALLING') AND id <> p_app_id
      AND (
        start_time = v_start_time
        OR (start_time < COALESCE(v_end_time, v_start_time)
            AND v_start_time < COALESCE(end_time, start_time))
        OR time_window = v_time_window
      )
  ) THEN
    RAISE EXCEPTION 'Kỹ thuật viên đã có lịch trùng hoặc chồng chéo vào khung giờ này' USING ERRCODE = 'P0001';
  END IF;

  PERFORM pg_advisory_xact_lock(hashtextextended('kiosk-reserve:' || p_kiosk_id::text, 0));
  SELECT * INTO k FROM kiosk_ops.kiosks WHERE id = p_kiosk_id FOR UPDATE;
  IF NOT FOUND OR k.status IN ('DISABLED', 'MAINTENANCE') OR k.seller_id IS NOT NULL THEN
    RAISE EXCEPTION 'Kiosk không tồn tại, đã bị vô hiệu hóa hoặc đang bảo trì' USING ERRCODE = 'P0001';
  END IF;

  SELECT count(*) FILTER (WHERE zone = 'WALK_IN'),
         count(*) FILTER (WHERE zone = 'PREORDER'),
         count(*)
  INTO v_w_count, v_p_count, v_total_slots
  FROM kiosk_ops.slots WHERE kiosk_id = k.id;
  IF k.requested_application_id IS NOT NULL AND k.requested_application_id IS DISTINCT FROM app.id THEN
    RAISE EXCEPTION 'Kiosk is reserved for another application' USING ERRCODE='P0001';
  END IF;
  IF app.pricing_mode='SLOT_PRICING' AND (v_w_count<>app.walk_in_slots OR v_p_count<>app.preorder_slots OR v_w_count+v_p_count<>v_total_slots) THEN
    RAISE EXCEPTION 'Kiosk layout does not match requested Walk-in and Pre-order counts' USING ERRCODE='22023';
  END IF;
  IF v_total_slots <> app.total_slots THEN
    RAISE EXCEPTION 'Kiosk cần có đúng tổng cộng % ô (hiện có %)', app.total_slots, v_total_slots USING ERRCODE = '22023';
  END IF;

  IF EXISTS (
    SELECT 1 FROM kiosk_ops.slots s
    WHERE s.kiosk_id = k.id
      AND (s.status <> 'FREE' OR s.current_seller_id IS NOT NULL OR s.bouquet_id IS NOT NULL
        OR s.hold_until IS NOT NULL OR s.hold_order_id IS NOT NULL
        OR EXISTS (SELECT 1 FROM kiosk_ops.slot_assignments a WHERE a.slot_id = s.id AND a.status = 'ACTIVE'))
  ) THEN
    RAISE EXCEPTION 'Kiosk % có ô không ở trạng thái sẵn sàng để gán (phải hoàn toàn FREE và chưa có shop thuê/chứa hoa)', k.id USING ERRCODE = 'P0001';
  END IF;
  IF EXISTS (
    SELECT 1 FROM kiosk_ops.kiosk_applications
    WHERE assigned_kiosk_id = p_kiosk_id AND id <> p_app_id
      AND status IN ('SCHEDULED', 'INSTALLING', 'AWAITING_HANDOVER', 'ACTIVE')
  ) THEN
    RAISE EXCEPTION 'Kiosk % đã được giữ hoặc bàn giao cho đơn khác', k.id USING ERRCODE = 'P0001';
  END IF;

  UPDATE kiosk_ops.kiosk_applications
  SET assigned_technician_id = p_tech_id, assigned_kiosk_id = p_kiosk_id,
      scheduled_date = p_scheduled_date,
      time_window = v_time_window,
      start_time = v_start_time, end_time = v_end_time,
      walk_in_slots = v_w_count, preorder_slots = v_p_count,
      status = 'SCHEDULED', updated_at = v_now
  WHERE id = app.id;

  PERFORM flow.audit(p_actor, 'KIOSK_APPLICATION_SCHEDULED', 'kiosk_applications', app.id,
    jsonb_build_object('tech', p_tech_id, 'kiosk', p_kiosk_id, 'date', p_scheduled_date,
      'window', v_time_window,
      'slot_count', v_total_slots, 'walk_in_slots', v_w_count, 'preorder_slots', v_p_count));
END $$;

COMMIT;
