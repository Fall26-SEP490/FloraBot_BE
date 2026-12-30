BEGIN;

ALTER TABLE kiosk_ops.mqtt_inbox ADD COLUMN IF NOT EXISTS retry_capable_hardware_id text;

CREATE OR REPLACE FUNCTION flow.seller_verified_unlock_retry(p_command uuid)
RETURNS boolean
LANGUAGE sql STABLE AS $$
    SELECT EXISTS (
        SELECT 1
        FROM kiosk_ops.unlock_tokens t
        JOIN kiosk_ops.kiosks k ON k.id = t.kiosk_id
        JOIN kiosk_ops.slots s ON s.id = t.slot_id AND s.kiosk_id = k.id
        JOIN kiosk_ops.slot_maintenance_sessions m ON m.current_cmd_id = t.cmd_id
            AND m.slot_id = s.id AND m.kiosk_id = k.id AND m.actor_id = t.issued_to_user_id
        JOIN kiosk_ops.mqtt_dispatches d ON d.cmd_id = t.cmd_id
            AND d.hardware_id_snapshot = k.hardware_id AND d.slot_id_snapshot = s.id
            AND d.relay_channel_snapshot = s.relay_channel
        JOIN kiosk_ops.flower_presence p ON p.kiosk_id = k.id
        LEFT JOIN kiosk_ops.slot_sensor_capabilities cap ON cap.slot_id = s.id AND cap.kiosk_id = k.id
            AND cap.relay_channel = s.relay_channel
        WHERE t.cmd_id = p_command AND t.purpose = 'SELLER_ACCESS' AND t.status = 'ACKED'
          AND t.door_opened_at IS NULL AND t.door_closed_at IS NULL AND t.expires_at > CURRENT_TIMESTAMP
          AND s.zone = 'WALK_IN' AND s.status = 'LOCKED' AND s.relay_channel BETWEEN 0 AND 3
          AND m.substate = 'Initial' AND m.stage IN ('AwaitLoading', 'AwaitRemoval')
          AND m.expires_at > CURRENT_TIMESTAMP
          AND k.status = 'ONLINE'
          AND k.last_heartbeat_at BETWEEN CURRENT_TIMESTAMP - interval '45 seconds' AND CURRENT_TIMESTAMP + interval '5 seconds'
          AND p.door_states[s.relay_channel + 1] = 1
          AND p.received_at >= CURRENT_TIMESTAMP - interval '45 seconds'
          AND p.observed_at BETWEEN
              extract(epoch FROM GREATEST(t.issued_at, CURRENT_TIMESTAMP - interval '45 seconds')) * 1000
              AND extract(epoch FROM CURRENT_TIMESTAMP + interval '5 seconds') * 1000
          AND ((cap.enabled AND cap.door_verified AND cap.presence_verified)
               OR (m.sensor_commissioning AND m.action = 'LOAD' AND m.previous_slot_status = 'RENTED_EMPTY'
                   AND s.bouquet_id IS NULL AND p.states[s.relay_channel + 1] = 0))
          AND EXISTS (
              SELECT 1 FROM kiosk_ops.mqtt_inbox i
              WHERE i.cmd_id = t.cmd_id AND i.kiosk_id = k.id AND i.event = 'ACK' AND i.disposition = 'APPLIED'
                AND i.retry_capable_hardware_id = k.hardware_id
                AND i.occurred_at >= date_trunc('second', t.issued_at)
                AND i.occurred_at <= CURRENT_TIMESTAMP - interval '31 seconds'
          )
          AND NOT EXISTS (
              SELECT 1 FROM kiosk_ops.mqtt_inbox i WHERE i.cmd_id = t.cmd_id
                AND (i.event IN ('OPENED','CLOSED') OR i.disposition = 'PENDING')
          )
    )
$$;

COMMIT;
