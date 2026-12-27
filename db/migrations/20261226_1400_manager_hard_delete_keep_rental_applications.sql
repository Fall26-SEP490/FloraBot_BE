BEGIN;

-- Keep seller rental applications as history when a manager permanently removes
-- an otherwise unleased kiosk. Only terminal applications and old ACTIVE
-- applications whose live kiosk lease has already ended are detached.
CREATE OR REPLACE FUNCTION flow.hard_delete_managed_kiosk(
  p_kiosk_id uuid,
  p_actor uuid
) RETURNS boolean
LANGUAGE plpgsql
AS $$
DECLARE
  k kiosk_ops.kiosks%ROWTYPE;
  v_code text;
  v_slot_count integer;
  v_unlinked_applications integer := 0;
BEGIN
  IF p_kiosk_id IS NULL OR p_actor IS NULL THEN
    RAISE EXCEPTION 'KIOSK_HARD_DELETE_INVALID_ARGUMENT' USING ERRCODE='22023';
  END IF;

  PERFORM flow.require_operations_manager(p_actor);
  PERFORM pg_advisory_xact_lock(hashtextextended('kiosk-hard-delete:'||p_kiosk_id::text,0));

  SELECT * INTO k FROM kiosk_ops.kiosks WHERE id=p_kiosk_id FOR UPDATE;
  IF NOT FOUND THEN RETURN false; END IF;

  IF NOT EXISTS (
    SELECT 1 FROM kiosk_ops.manager_kiosks
    WHERE kiosk_id=p_kiosk_id AND manager_id=p_actor
  ) THEN
    RAISE EXCEPTION 'KIOSK_HARD_DELETE_MANAGER_SCOPE_REQUIRED' USING ERRCODE='42501';
  END IF;

  IF k.status NOT IN ('OFFLINE','DISABLED') THEN
    RAISE EXCEPTION 'KIOSK_HARD_DELETE_MUST_BE_OFFLINE' USING ERRCODE='P0001';
  END IF;

  IF k.seller_id IS NOT NULL OR EXISTS (
    SELECT 1 FROM kiosk_ops.slots s
    WHERE s.kiosk_id=p_kiosk_id AND s.current_seller_id IS NOT NULL
  ) OR EXISTS (
    SELECT 1 FROM kiosk_ops.slot_assignments a
    JOIN kiosk_ops.slots s ON s.id=a.slot_id
    WHERE s.kiosk_id=p_kiosk_id AND a.status='ACTIVE'
  ) THEN
    RAISE EXCEPTION 'KIOSK_HARD_DELETE_SELLER_ASSIGNED' USING ERRCODE='P0001';
  END IF;

  IF EXISTS (
    SELECT 1 FROM identity.subscriptions sub
    WHERE sub.kiosk_id=p_kiosk_id AND sub.status IN ('ACTIVE','PENDING_PAYMENT')
  ) THEN
    RAISE EXCEPTION 'KIOSK_HARD_DELETE_LEASE_REMAINS' USING ERRCODE='P0001';
  END IF;

  IF EXISTS (
    SELECT 1 FROM kiosk_ops.kiosk_applications app
    WHERE app.assigned_kiosk_id=p_kiosk_id
      AND app.status IN (
        'AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED',
        'INSTALLING','AWAITING_HANDOVER','REFUND_PENDING'
      )
  ) OR EXISTS (
    SELECT 1 FROM kiosk_ops.kiosk_terminations t
    WHERE t.kiosk_id=p_kiosk_id AND t.status IN ('REQUESTED','ACCEPTED')
  ) THEN
    RAISE EXCEPTION 'KIOSK_HARD_DELETE_ONBOARDING_IN_PROGRESS' USING ERRCODE='P0001';
  END IF;

  IF EXISTS (
    SELECT 1 FROM kiosk_ops.slots s
    WHERE s.kiosk_id=p_kiosk_id
      AND (s.status<>'FREE' OR s.current_seller_id IS NOT NULL OR s.bouquet_id IS NOT NULL
        OR s.hold_until IS NOT NULL OR s.hold_order_id IS NOT NULL)
  ) OR EXISTS (
    SELECT 1 FROM kiosk_ops.accessories a
    WHERE a.kiosk_id=p_kiosk_id AND a.stock_quantity>0
  ) THEN
    RAISE EXCEPTION 'KIOSK_HARD_DELETE_SLOTS_NOT_EMPTY' USING ERRCODE='P0001';
  END IF;

  SELECT count(*) INTO v_slot_count FROM kiosk_ops.slots WHERE kiosk_id=p_kiosk_id;
  v_code := k.code;

  -- Keep application rows and their payment/refund history. Their kiosk FK is
  -- cleared only after the checks above prove there is no current lease,
  -- onboarding, or unresolved application refund.
  BEGIN
    UPDATE kiosk_ops.kiosk_applications
    SET assigned_kiosk_id=NULL, updated_at=public.app_now()
    WHERE assigned_kiosk_id=p_kiosk_id
      AND status IN ('CANCELLED','REFUNDED','REJECTED','ACTIVE');
    GET DIAGNOSTICS v_unlinked_applications = ROW_COUNT;

    DELETE FROM kiosk_ops.manager_kiosks WHERE kiosk_id=p_kiosk_id;
    DELETE FROM kiosk_ops.slots WHERE kiosk_id=p_kiosk_id;
    DELETE FROM kiosk_ops.kiosks WHERE id=p_kiosk_id;
  EXCEPTION WHEN foreign_key_violation THEN
    RAISE EXCEPTION 'KIOSK_HARD_DELETE_HAS_HISTORY' USING ERRCODE='P0001';
  END;

  PERFORM flow.audit(p_actor,'KIOSK_HARD_DELETED','kiosks',p_kiosk_id,
    jsonb_build_object(
      'code',v_code,
      'slot_count',v_slot_count,
      'unlinked_application_count',v_unlinked_applications
    ));
  RETURN true;
END;
$$;

COMMIT;
