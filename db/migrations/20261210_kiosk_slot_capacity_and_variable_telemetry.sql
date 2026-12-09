-- Allow an Operations Manager to grow an unassigned rental kiosk, deriving the
-- requested capacity from Walk-in + Pre-order counts. Extend verified telemetry
-- from four fixed channels to the relay range supported by the device protocol.
BEGIN;

ALTER TABLE kiosk_ops.slot_sensor_capabilities
  DROP CONSTRAINT IF EXISTS slot_sensor_capabilities_relay_channel_check;
ALTER TABLE kiosk_ops.slot_sensor_capabilities
  ADD CONSTRAINT slot_sensor_capabilities_relay_channel_check
  CHECK (relay_channel BETWEEN 0 AND 63);

ALTER TABLE kiosk_ops.flower_presence
  DROP CONSTRAINT IF EXISTS flower_presence_states_check;
ALTER TABLE kiosk_ops.flower_presence
  ADD CONSTRAINT flower_presence_states_check
  CHECK (
    array_length(states, 1) BETWEEN 4 AND 64
    AND array_lower(states, 1) = 1
    AND states <@ ARRAY[-1,0,1]
    AND array_position(states, NULL) IS NULL
  );
ALTER TABLE kiosk_ops.flower_presence
  DROP CONSTRAINT IF EXISTS flower_presence_door_states_shape_check,
  DROP CONSTRAINT IF EXISTS flower_presence_door_cycles_shape_check,
  DROP CONSTRAINT IF EXISTS flower_presence_door_cycle_times_shape_check;
ALTER TABLE kiosk_ops.flower_presence
  ADD CONSTRAINT flower_presence_door_states_shape_check CHECK (
    door_states IS NULL OR (
      array_length(door_states, 1) BETWEEN 4 AND 64
      AND array_length(door_states, 1) = array_length(states, 1)
      AND array_lower(door_states, 1) = 1
      AND door_states <@ ARRAY[-1,0,1]
      AND array_position(door_states, NULL) IS NULL
    )
  ),
  ADD CONSTRAINT flower_presence_door_cycles_shape_check CHECK (
    door_cycles IS NULL OR (
      array_length(door_cycles, 1) BETWEEN 4 AND 64
      AND array_length(door_cycles, 1) = array_length(states, 1)
      AND array_lower(door_cycles, 1) = 1
      AND door_cycles <@ ARRAY[0,1,2,3,4,5,6]
      AND array_position(door_cycles, NULL) IS NULL
    )
  ),
  ADD CONSTRAINT flower_presence_door_cycle_times_shape_check CHECK (
    door_cycle_times IS NULL OR (
      array_length(door_cycle_times, 1) BETWEEN 4 AND 64
      AND array_length(door_cycle_times, 1) = array_length(states, 1)
      AND array_lower(door_cycle_times, 1) = 1
      AND array_position(door_cycle_times, NULL) IS NULL
      AND 0 <= ALL(door_cycle_times)
    )
  );

CREATE OR REPLACE FUNCTION flow.update_manager_rental_kiosk(
  p_kiosk_id uuid,
  p_name text,
  p_address text,
  p_region text,
  p_latitude double precision,
  p_longitude double precision,
  p_walk_in_slots integer,
  p_preorder_slots integer,
  p_annual_rental_price bigint,
  p_actor uuid
) RETURNS timestamptz
LANGUAGE plpgsql
AS $$
DECLARE
  k kiosk_ops.kiosks%ROWTYPE;
  v_current_slots integer;
  v_total_slots integer;
  v_next_relay integer;
  v_slot_number integer := 1;
  v_slot_code text;
  i integer;
  v_now timestamptz := public.app_now();
BEGIN
  IF NOT EXISTS (
    SELECT 1 FROM identity.users
    WHERE id = p_actor AND role = 'OPERATIONS_MANAGER' AND status = 'ACTIVE'
  ) THEN
    RAISE EXCEPTION 'Only an active Operations Manager can update kiosk inventory' USING ERRCODE = '42501';
  END IF;

  IF p_kiosk_id IS NULL
     OR nullif(btrim(p_name), '') IS NULL OR length(btrim(p_name)) NOT BETWEEN 2 AND 120
     OR nullif(btrim(p_address), '') IS NULL OR length(btrim(p_address)) > 200
     OR nullif(btrim(p_region), '') IS NULL OR length(btrim(p_region)) > 50
     OR p_latitude IS NULL OR p_latitude NOT BETWEEN -90 AND 90
     OR p_longitude IS NULL OR p_longitude NOT BETWEEN -180 AND 180
     OR p_walk_in_slots IS NULL OR p_preorder_slots IS NULL
     OR p_walk_in_slots NOT BETWEEN 0 AND 50 OR p_preorder_slots NOT BETWEEN 0 AND 50
     OR p_annual_rental_price IS NULL OR p_annual_rental_price NOT BETWEEN 1 AND 9007199254740991 THEN
    RAISE EXCEPTION 'Invalid kiosk details, layout or annual rental price' USING ERRCODE = '22023';
  END IF;
  v_total_slots := p_walk_in_slots + p_preorder_slots;
  IF v_total_slots NOT BETWEEN 1 AND 50 THEN
    RAISE EXCEPTION 'Walk-in plus Pre-order capacity must be between 1 and 50' USING ERRCODE = '22023';
  END IF;

  PERFORM pg_advisory_xact_lock(hashtextextended('kiosk-reserve:' || p_kiosk_id::text, 0));
  PERFORM pg_advisory_xact_lock(hashtextextended('kiosk-archive:' || p_kiosk_id::text, 0));
  SELECT * INTO k FROM kiosk_ops.kiosks WHERE id = p_kiosk_id FOR UPDATE;
  IF NOT FOUND THEN
    RAISE EXCEPTION 'Kiosk not found' USING ERRCODE = 'P0002';
  END IF;
  IF k.status = 'DISABLED' THEN
    RAISE EXCEPTION 'Archived kiosk cannot be updated' USING ERRCODE = 'P0001';
  END IF;
  IF k.seller_id IS NOT NULL THEN
    RAISE EXCEPTION 'Kiosk is currently assigned to a Seller' USING ERRCODE = 'P0001';
  END IF;
  IF EXISTS (
    SELECT 1 FROM kiosk_ops.kiosk_applications a
    WHERE a.assigned_kiosk_id = p_kiosk_id
      AND a.status IN ('AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED','INSTALLING',
                       'AWAITING_HANDOVER','ACTIVE','REFUND_PENDING')
  ) THEN
    RAISE EXCEPTION 'Kiosk is reserved by a rental application' USING ERRCODE = 'P0001';
  END IF;

  PERFORM 1 FROM kiosk_ops.slots WHERE kiosk_id = p_kiosk_id ORDER BY id FOR UPDATE;
  SELECT count(*) INTO v_current_slots FROM kiosk_ops.slots WHERE kiosk_id = p_kiosk_id;
  IF v_current_slots NOT BETWEEN 1 AND 50 THEN
    RAISE EXCEPTION 'Kiosk must have between 1 and 50 existing slots' USING ERRCODE = 'P0001';
  END IF;
  IF v_total_slots < v_current_slots THEN
    RAISE EXCEPTION 'Slot capacity cannot be reduced through this update API' USING ERRCODE = 'P0001';
  END IF;
  IF EXISTS (
    SELECT 1 FROM kiosk_ops.slots s
    WHERE s.kiosk_id = p_kiosk_id
      AND (s.status <> 'FREE' OR s.current_seller_id IS NOT NULL OR s.bouquet_id IS NOT NULL
        OR s.hold_until IS NOT NULL OR s.hold_order_id IS NOT NULL
        OR EXISTS (SELECT 1 FROM kiosk_ops.slot_assignments a WHERE a.slot_id = s.id AND a.status = 'ACTIVE'))
  ) THEN
    RAISE EXCEPTION 'All kiosk slots must be empty and unassigned before updating its layout' USING ERRCODE = 'P0001';
  END IF;

  SELECT coalesce(max(relay_channel)::integer, -1) + 1
  INTO v_next_relay FROM kiosk_ops.slots WHERE kiosk_id = p_kiosk_id;
  IF v_next_relay + (v_total_slots - v_current_slots) > 64 THEN
    RAISE EXCEPTION 'Relay channel capacity is limited to 64 unique channels' USING ERRCODE = '22023';
  END IF;

  UPDATE kiosk_ops.kiosks
  SET name = btrim(p_name), address = btrim(p_address), region = btrim(p_region),
      latitude = p_latitude, longitude = p_longitude, annual_rental_price = p_annual_rental_price,
      updated_at = v_now
  WHERE id = p_kiosk_id;

  -- Add slots without changing existing IDs/history. Use the first unused S01..S50 code
  -- and a new unique relay channel for each additional physical compartment.
  FOR i IN 1..(v_total_slots - v_current_slots) LOOP
    LOOP
      IF v_slot_number > 50 THEN
        RAISE EXCEPTION 'No slot code remains for the requested capacity' USING ERRCODE = '22023';
      END IF;
      v_slot_code := 'S' || lpad(v_slot_number::text, 2, '0');
      v_slot_number := v_slot_number + 1;
      EXIT WHEN NOT EXISTS (
        SELECT 1 FROM kiosk_ops.slots WHERE kiosk_id = p_kiosk_id AND slot_code = v_slot_code
      );
    END LOOP;
    INSERT INTO kiosk_ops.slots(kiosk_id, slot_code, zone, relay_channel, status)
    VALUES (p_kiosk_id, v_slot_code,
      CASE WHEN v_current_slots + i <= p_walk_in_slots THEN 'WALK_IN' ELSE 'PREORDER' END,
      (v_next_relay + i - 1)::smallint, 'FREE');
  END LOOP;

  PERFORM set_config('florabot.manager_rental_inventory_update', p_actor::text, true);
  WITH ordered_slots AS (
    SELECT id, row_number() OVER (ORDER BY relay_channel, slot_code, id) AS position
    FROM kiosk_ops.slots WHERE kiosk_id = p_kiosk_id
  )
  UPDATE kiosk_ops.slots s
  SET zone = CASE WHEN o.position <= p_walk_in_slots THEN 'WALK_IN' ELSE 'PREORDER' END,
      row_version = row_version + 1,
      updated_at = v_now
  FROM ordered_slots o
  WHERE s.id = o.id
    AND s.zone IS DISTINCT FROM CASE WHEN o.position <= p_walk_in_slots THEN 'WALK_IN' ELSE 'PREORDER' END;
  PERFORM set_config('florabot.manager_rental_inventory_update', '', true);

  PERFORM flow.audit(p_actor, 'KIOSK_RENTAL_OFFER_UPDATED', 'kiosks', p_kiosk_id,
    jsonb_build_object(
      'previous_name', k.name, 'name', btrim(p_name),
      'previous_address', k.address, 'address', btrim(p_address),
      'previous_region', k.region, 'region', btrim(p_region),
      'previous_latitude', k.latitude, 'latitude', p_latitude,
      'previous_longitude', k.longitude, 'longitude', p_longitude,
      'previous_annual_rental_price', k.annual_rental_price, 'annual_rental_price', p_annual_rental_price,
      'previous_total_slots', v_current_slots, 'total_slots', v_total_slots,
      'walk_in_slots', p_walk_in_slots, 'preorder_slots', p_preorder_slots
    ));
  RETURN v_now;
END;
$$;

COMMIT;
