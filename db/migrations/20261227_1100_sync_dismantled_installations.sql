BEGIN;

-- The termination has the original seller and kiosk even after the kiosk is
-- assigned again. Match only installations handed over before that request.
CREATE FUNCTION flow.mark_dismantled_installation_returned() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  UPDATE kiosk_ops.kiosk_applications AS app
  SET status = 'RETURNED', updated_at = GREATEST(app.updated_at, NEW.completed_at)
  WHERE app.status = 'ACTIVE'
    AND app.assigned_kiosk_id = NEW.kiosk_id
    AND app.seller_id = NEW.seller_id
    AND app.handover_at <= NEW.created_at;
  RETURN NEW;
END;
$$;

CREATE TRIGGER mark_dismantled_installation_returned
AFTER UPDATE OF status ON kiosk_ops.kiosk_terminations
FOR EACH ROW
WHEN (OLD.status IS DISTINCT FROM NEW.status AND NEW.status = 'COMPLETED')
EXECUTE FUNCTION flow.mark_dismantled_installation_returned();

-- Reconcile historical rows without changing a later installation of the same
-- kiosk. Keep the original handover date and recorded termination evidence.
UPDATE kiosk_ops.kiosk_applications AS app
SET status = 'RETURNED', updated_at = GREATEST(app.updated_at, public.app_now())
WHERE app.status = 'ACTIVE'
  AND EXISTS (
    SELECT 1
    FROM kiosk_ops.kiosk_terminations AS termination
    WHERE termination.kiosk_id = app.assigned_kiosk_id
      AND termination.seller_id = app.seller_id
      AND termination.status = 'COMPLETED'
      AND termination.completed_at IS NOT NULL
      AND app.handover_at <= termination.created_at
  );

COMMIT;
