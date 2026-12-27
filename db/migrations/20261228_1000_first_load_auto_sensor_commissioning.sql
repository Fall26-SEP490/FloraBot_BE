BEGIN;

-- Mark the first LOAD session that is proving a slot's real sensor telemetry.
-- The capability is enrolled only after an authenticated door cycle and a
-- fresh flower-present observation complete successfully.
ALTER TABLE kiosk_ops.slot_maintenance_sessions
    ADD COLUMN IF NOT EXISTS sensor_commissioning boolean NOT NULL DEFAULT false;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'slot_maintenance_sensor_commissioning_load_only'
          AND conrelid = 'kiosk_ops.slot_maintenance_sessions'::regclass
    ) THEN
        ALTER TABLE kiosk_ops.slot_maintenance_sessions
            ADD CONSTRAINT slot_maintenance_sensor_commissioning_load_only
            CHECK (NOT sensor_commissioning OR action = 'LOAD');
    END IF;
END;
$$;

COMMIT;
