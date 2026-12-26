BEGIN;

CREATE OR REPLACE FUNCTION flow.transition_staff_task(
  p_id uuid,
  p_actor uuid,
  p_version integer,
  p_status text,
  p_report text
) RETURNS integer LANGUAGE plpgsql AS $$
DECLARE
  t kiosk_ops.staff_tasks;
  v_actor_role text;
  v_actor_seller uuid;
BEGIN
  SELECT role, seller_id INTO v_actor_role, v_actor_seller
  FROM identity.users WHERE id = p_actor AND status = 'ACTIVE' FOR SHARE;
  IF v_actor_role IS NULL OR v_actor_role NOT IN ('ADMIN', 'OPERATIONS_MANAGER', 'SELLER', 'TECHNICIAN', 'SELLER_STAFF') THEN
    RAISE EXCEPTION 'Access denied' USING ERRCODE = '42501';
  END IF;
  SELECT * INTO t FROM kiosk_ops.staff_tasks WHERE id = p_id FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Task not found' USING ERRCODE = 'P0002'; END IF;

  IF v_actor_role = 'TECHNICIAN' THEN
    IF t.assignee_id <> p_actor OR t.kind NOT IN ('INCIDENT', 'KIOSK_REMOVAL') THEN
      RAISE EXCEPTION 'Task not found' USING ERRCODE = 'P0002';
    END IF;
  ELSIF v_actor_role = 'SELLER_STAFF' THEN
    IF t.assignee_id <> p_actor OR t.kind <> 'DELIVERY' OR t.seller_id IS DISTINCT FROM v_actor_seller THEN
      RAISE EXCEPTION 'Task not found' USING ERRCODE = 'P0002';
    END IF;
  ELSIF v_actor_role = 'OPERATIONS_MANAGER' THEN
    IF t.kind NOT IN ('INCIDENT', 'KIOSK_REMOVAL')
       OR NOT EXISTS (SELECT 1 FROM kiosk_ops.manager_kiosks WHERE manager_id = p_actor AND kiosk_id = t.kiosk_id) THEN
      RAISE EXCEPTION 'Task not found' USING ERRCODE = 'P0002';
    END IF;
  ELSIF v_actor_role = 'SELLER' THEN
    IF t.kind <> 'DELIVERY' OR t.seller_id IS DISTINCT FROM v_actor_seller THEN
      RAISE EXCEPTION 'Task not found' USING ERRCODE = 'P0002';
    END IF;
  END IF;

  IF p_version IS DISTINCT FROM t.version THEN
    RAISE EXCEPTION 'Task changed; reload first' USING ERRCODE = '40001';
  END IF;
  IF p_status = 'COMPLETED' AND t.kind = 'KIOSK_REMOVAL' AND EXISTS (
    SELECT 1 FROM kiosk_ops.kiosk_terminations WHERE correlated_task_id = t.id AND status = 'ACCEPTED'
  ) THEN
    RAISE EXCEPTION 'Manager must confirm completion through the kiosk termination request' USING ERRCODE = '22023';
  END IF;

  IF p_status IS NULL OR NOT (
    (v_actor_role IN ('TECHNICIAN', 'SELLER_STAFF') AND t.status = 'ASSIGNED' AND p_status = 'IN_PROGRESS') OR
    (v_actor_role IN ('TECHNICIAN', 'SELLER_STAFF') AND t.status = 'IN_PROGRESS' AND p_status = 'SUBMITTED') OR
    (v_actor_role IN ('ADMIN', 'OPERATIONS_MANAGER', 'SELLER') AND t.status = 'SUBMITTED' AND p_status IN ('COMPLETED', 'IN_PROGRESS')) OR
    (v_actor_role IN ('ADMIN', 'OPERATIONS_MANAGER', 'SELLER') AND t.status IN ('ASSIGNED', 'IN_PROGRESS', 'SUBMITTED') AND p_status = 'CANCELLED')
  ) THEN
    RAISE EXCEPTION 'Invalid task transition' USING ERRCODE = '22023';
  END IF;
  IF p_report IS NOT NULL AND btrim(p_report) <> ''
     AND (length(btrim(p_report)) < 10 OR length(btrim(p_report)) > 2000) THEN
    RAISE EXCEPTION 'Provide a report of 10 to 2000 characters' USING ERRCODE = '22023';
  END IF;
  -- A staff member can start assigned work without submitting a report.
  IF (p_report IS NULL OR btrim(p_report) = '')
     AND NOT (t.status = 'ASSIGNED' AND p_status = 'IN_PROGRESS') THEN
    IF p_status <> 'SUBMITTED' OR t.kind <> 'KIOSK_REMOVAL' OR NOT EXISTS (
      SELECT 1 FROM notify.attachments a
      WHERE a.owner_service = 'kiosk_ops' AND a.owner_type = 'staff_task'
        AND a.owner_id = t.id AND a.phase = 'EVIDENCE'
        AND a.sha256 IS NOT NULL AND length(a.sha256) > 0 AND a.size_bytes > 0
        AND a.mime_type IN ('image/jpeg', 'image/png', 'image/webp')
    ) THEN
      RAISE EXCEPTION 'Provide a dismantling report or attach a valid photo before submitting' USING ERRCODE = '22023';
    END IF;
  END IF;

  UPDATE kiosk_ops.staff_tasks
  SET status = p_status, report = nullif(btrim(p_report), ''), version = version + 1, updated_at = public.app_now()
  WHERE id = p_id;
  PERFORM flow.audit(p_actor, 'STAFF_TASK_UPDATED', 'staff_tasks', p_id,
    jsonb_build_object('from', t.status, 'to', p_status, 'report', btrim(p_report), 'version', t.version + 1));
  RETURN t.version + 1;
END $$;

COMMIT;
