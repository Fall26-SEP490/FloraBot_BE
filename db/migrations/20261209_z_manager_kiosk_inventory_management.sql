-- Let an Operations Manager maintain an unassigned rental offer without changing
-- the physical kiosk identity or bypassing the existing slot-zone guard.
BEGIN;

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
  v_total integer;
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
     OR p_walk_in_slots + p_preorder_slots NOT BETWEEN 1 AND 50
     OR p_annual_rental_price IS NULL OR p_annual_rental_price NOT BETWEEN 1 AND 9007199254740991 THEN
    RAISE EXCEPTION 'Invalid kiosk details, layout or annual rental price' USING ERRCODE = '22023';
  END IF;

  -- Serialize against a renter reserving this offer and against soft archival.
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
  SELECT count(*) INTO v_total FROM kiosk_ops.slots WHERE kiosk_id = p_kiosk_id;
  IF v_total NOT BETWEEN 1 AND 50 OR p_walk_in_slots + p_preorder_slots <> v_total THEN
    RAISE EXCEPTION 'New Walk-in and Pre-order counts must match the physical kiosk capacity' USING ERRCODE = '22023';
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

  UPDATE kiosk_ops.kiosks
  SET name = btrim(p_name), address = btrim(p_address), region = btrim(p_region),
      latitude = p_latitude, longitude = p_longitude, annual_rental_price = p_annual_rental_price,
      updated_at = v_now
  WHERE id = p_kiosk_id;

  -- Keep the existing slot IDs, relay mapping and history. Only their rental zone changes.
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
      'walk_in_slots', p_walk_in_slots, 'preorder_slots', p_preorder_slots, 'total_slots', v_total
    ));
  RETURN v_now;
END;
$$;

CREATE OR REPLACE FUNCTION flow.prevent_slot_zone_change() RETURNS trigger
LANGUAGE plpgsql
AS $$
DECLARE
  v_actor_text text;
BEGIN
  IF NEW.zone IS NOT DISTINCT FROM OLD.zone THEN
    RETURN NEW;
  END IF;

  IF EXISTS (
    SELECT 1 FROM kiosk_ops.slot_layout_requests r
    WHERE r.id::text = nullif(current_setting('florabot.slot_layout_request', true), '')
      AND r.status = 'APPLYING' AND r.kiosk_id = OLD.kiosk_id
      AND OLD.status = 'RENTED_EMPTY' AND OLD.bouquet_id IS NULL
      AND OLD.hold_order_id IS NULL AND OLD.hold_until IS NULL
      AND OLD.current_seller_id = r.seller_id
  ) THEN
    RETURN NEW;
  END IF;

  v_actor_text := nullif(current_setting('florabot.manager_rental_inventory_update', true), '');
  IF v_actor_text IS NOT NULL
     AND EXISTS (
       SELECT 1 FROM identity.users u
       WHERE u.id = v_actor_text::uuid AND u.role = 'OPERATIONS_MANAGER' AND u.status = 'ACTIVE'
     )
     AND EXISTS (
       SELECT 1 FROM kiosk_ops.kiosks k
       WHERE k.id = OLD.kiosk_id AND k.seller_id IS NULL AND k.status <> 'DISABLED'
     )
     AND OLD.status = 'FREE' AND OLD.current_seller_id IS NULL AND OLD.bouquet_id IS NULL
     AND OLD.hold_order_id IS NULL AND OLD.hold_until IS NULL
     AND NOT EXISTS (
       SELECT 1 FROM kiosk_ops.slot_assignments a WHERE a.slot_id = OLD.id AND a.status = 'ACTIVE'
     )
     AND NOT EXISTS (
       SELECT 1 FROM kiosk_ops.kiosk_applications app
       WHERE app.assigned_kiosk_id = OLD.kiosk_id
         AND app.status IN ('AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED','INSTALLING',
                            'AWAITING_HANDOVER','ACTIVE','REFUND_PENDING')
     ) THEN
    RETURN NEW;
  END IF;

  RAISE EXCEPTION 'Zone changes require an approved layout request or safe Manager inventory update'
    USING ERRCODE = '42501';
END
$$;

COMMIT;
