BEGIN;

-- Link a Seller maintenance session to one Manager-visible DEVICE_FAULT.
-- The Seller's retrieval/replacement task remains in the Seller workspace.
CREATE TABLE IF NOT EXISTS kiosk_ops.slot_maintenance_incidents (
  session_id uuid PRIMARY KEY REFERENCES kiosk_ops.slot_maintenance_sessions(id) ON DELETE CASCADE,
  incident_id uuid NOT NULL UNIQUE REFERENCES ordering.disputes(id),
  created_at timestamptz NOT NULL DEFAULT public.app_now()
);

COMMIT;
