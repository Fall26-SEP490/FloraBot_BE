BEGIN;

-- INC-07: kiosk-wide incidents have no slot telemetry or door cycle.
CREATE OR REPLACE FUNCTION flow.require_kiosk_incident_photo(p_task uuid,p_staff uuid,p_since timestamptz)
RETURNS void LANGUAGE plpgsql AS $$
BEGIN
  PERFORM 1 FROM notify.attachments a
    WHERE a.owner_service='kiosk_ops' AND a.owner_type='staff_task' AND a.owner_id=p_task
      AND a.phase='EVIDENCE' AND a.uploaded_by=p_staff AND NOT a.is_hidden AND a.created_at>=p_since
      AND a.size_bytes>0 AND length(a.sha256)>0 AND a.mime_type IN ('image/jpeg','image/png','image/webp')
    LIMIT 1 FOR SHARE;
  IF NOT FOUND THEN RAISE EXCEPTION 'REPAIR_EVIDENCE_REQUIRED' USING ERRCODE='P4090'; END IF;
END $$;

CREATE OR REPLACE FUNCTION flow.staff_resolve_incident(p_id uuid,p_task uuid,p_actor uuid,p_version integer,p_report text)
RETURNS integer LANGUAGE plpgsql AS $$
DECLARE
  t kiosk_ops.staff_tasks;
  previous kiosk_ops.staff_incident_actions;
  d ordering.disputes;
  v_actor_role text;
BEGIN
  SELECT role INTO v_actor_role FROM identity.users WHERE id = p_actor AND status = 'ACTIVE' FOR SHARE;
  IF v_actor_role IS NULL OR v_actor_role <> 'TECHNICIAN' THEN
    RAISE EXCEPTION 'Active technician required' USING ERRCODE = '42501';
  END IF;

  SELECT * INTO t FROM kiosk_ops.staff_tasks WHERE id = p_task AND assignee_id = p_actor AND kind = 'INCIDENT' FOR UPDATE;
  IF NOT FOUND THEN
    RAISE EXCEPTION 'Task not found' USING ERRCODE = 'P0002';
  END IF;

  IF p_id IS NULL OR p_report IS NULL OR length(btrim(p_report)) NOT BETWEEN 10 AND 2000 THEN
    RAISE EXCEPTION 'Invalid resolution report' USING ERRCODE = '22023';
  END IF;

  PERFORM pg_advisory_xact_lock(hashtextextended('staff-incident:' || p_id::text, 0));
  SELECT * INTO previous FROM kiosk_ops.staff_incident_actions WHERE id = p_id;
  IF FOUND THEN
    IF previous.task_id <> p_task OR previous.actor_id <> p_actor OR previous.request_version IS DISTINCT FROM p_version OR previous.report <> btrim(p_report) THEN
      RAISE EXCEPTION 'Operation ID already used' USING ERRCODE = '40001';
    END IF;
    RETURN previous.result_version;
  END IF;

  IF t.version IS DISTINCT FROM p_version OR t.status <> 'IN_PROGRESS' THEN
    RAISE EXCEPTION 'Task changed; reload first' USING ERRCODE = '40001';
  END IF;

  SELECT * INTO d FROM ordering.disputes WHERE id = t.incident_id AND kiosk_id = t.kiosk_id AND kind IN ('DEVICE_FAULT', 'DISPENSE_FAILED') FOR UPDATE;
  IF NOT FOUND OR d.status <> 'OPEN' THEN
    RAISE EXCEPTION 'Incident is no longer open' USING ERRCODE = '40001';
  END IF;

  IF d.slot_id IS NOT NULL THEN
    RAISE EXCEPTION 'Use technical repair for slots' USING ERRCODE='40001';
  END IF;
  PERFORM flow.require_kiosk_incident_photo(t.id,t.assignee_id,t.created_at);
  UPDATE kiosk_ops.staff_tasks SET status = 'SUBMITTED', report = btrim(p_report), version = version + 1, updated_at = public.app_now() WHERE id = t.id;
  INSERT INTO kiosk_ops.staff_incident_actions(id, task_id, actor_id, incident_id, request_version, result_version, report)
  VALUES (p_id, t.id, p_actor, d.id, p_version, t.version + 1, btrim(p_report));
  PERFORM flow.audit(p_actor, 'STAFF_INCIDENT_SUBMITTED', 'staff_tasks', t.id, jsonb_build_object('from', t.status, 'to', 'SUBMITTED', 'report', btrim(p_report), 'operation', p_id));
  RETURN t.version + 1;
END $$;

CREATE OR REPLACE FUNCTION flow.accept_kiosk_incident(p_task uuid,p_actor uuid,p_version integer,p_report text)
RETURNS integer LANGUAGE plpgsql AS $$
DECLARE t kiosk_ops.staff_tasks; d ordering.disputes; result_version integer;
BEGIN
  -- Reuse the role, manager scope, state, version and audit checks. Any failure rolls back both writes.
  result_version := flow.transition_staff_task(p_task,p_actor,p_version,'COMPLETED',p_report);
  SELECT * INTO t FROM kiosk_ops.staff_tasks WHERE id=p_task AND kind='INCIDENT';
  IF NOT FOUND THEN RAISE EXCEPTION 'Task changed' USING ERRCODE='40001'; END IF;
  SELECT * INTO d FROM ordering.disputes WHERE id=t.incident_id AND kiosk_id=t.kiosk_id
    AND kind IN ('DEVICE_FAULT','DISPENSE_FAILED') AND slot_id IS NULL FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'Incident changed' USING ERRCODE='40001'; END IF;
  IF d.status='OPEN' THEN
    PERFORM flow.require_kiosk_incident_photo(t.id,t.assignee_id,t.created_at);
    PERFORM flow.resolve_device_fault(d.id,p_actor,btrim(p_report));
  ELSIF d.status <> 'RESOLVED_FIXED' OR NOT EXISTS (
    SELECT 1 FROM kiosk_ops.staff_incident_actions a WHERE a.task_id=t.id AND a.incident_id=d.id
      AND a.actor_id=d.decided_by AND a.result_version=p_version
  ) THEN
    RAISE EXCEPTION 'Incident changed' USING ERRCODE='40001';
  END IF;
  -- Pre-migration submissions already closed by this technician need only the task transition.
  RETURN result_version;
END $$;

-- INC-30: serialize assignments even when the incident IDs differ.
CREATE OR REPLACE FUNCTION flow.guard_incident_slot_assignment()
RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE target_slot uuid;
BEGIN
  SELECT slot_id INTO target_slot FROM ordering.disputes WHERE id=NEW.incident_id;
  IF target_slot IS NULL THEN RETURN NEW; END IF;
  PERFORM pg_advisory_xact_lock(hashtextextended('incident-slot:'||target_slot::text,0));
  IF EXISTS (SELECT 1 FROM kiosk_ops.staff_tasks t JOIN ordering.disputes d ON d.id=t.incident_id
      WHERE d.slot_id=target_slot AND t.kind='INCIDENT' AND t.id<>NEW.id
        AND t.status IN ('ASSIGNED','IN_PROGRESS','SUBMITTED')) THEN
    RAISE EXCEPTION 'REPAIR_SLOT_ALREADY_ASSIGNED' USING ERRCODE='P4090';
  END IF;
  RETURN NEW;
END $$;
DROP TRIGGER IF EXISTS guard_incident_slot_assignment ON kiosk_ops.staff_tasks;
CREATE TRIGGER guard_incident_slot_assignment BEFORE INSERT ON kiosk_ops.staff_tasks
FOR EACH ROW WHEN (NEW.kind='INCIDENT' AND NEW.status IN ('ASSIGNED','IN_PROGRESS','SUBMITTED'))
EXECUTE FUNCTION flow.guard_incident_slot_assignment();

COMMIT;
