BEGIN;

-- p_qr is retained for legacy callers but codes are server-owned.
CREATE OR REPLACE FUNCTION flow.complete_preorder_loading(p_challenge uuid, p_request uuid, p_slot uuid,
                                                p_actor uuid, p_task uuid, p_qr text)
RETURNS uuid LANGUAGE plpgsql AS $$
DECLARE
    session_row kiosk_ops.preorder_loading_sessions;
    binding kiosk_ops.maintenance_access_challenges;
    target record;
    bouquet uuid;
    generated_qr text;
BEGIN
    SELECT * INTO session_row FROM kiosk_ops.preorder_loading_sessions
    WHERE challenge_id=p_challenge AND request_id=p_request AND slot_id=p_slot FOR UPDATE;
    IF NOT FOUND THEN RETURN NULL; END IF;
    SELECT * INTO binding FROM kiosk_ops.maintenance_access_challenges
    WHERE id=p_challenge AND actor_id=p_actor AND task_id IS NOT DISTINCT FROM p_task;
    IF NOT FOUND THEN RETURN NULL; END IF;

    IF p_task IS NOT NULL THEN
        PERFORM 1 FROM kiosk_ops.staff_tasks
        WHERE id=p_task AND assignee_id=p_actor AND status='IN_PROGRESS' FOR UPDATE;
        IF NOT FOUND THEN RETURN NULL; END IF;
    END IF;
    PERFORM 1 FROM identity.users
    WHERE id=p_actor AND role=binding.actor_role AND seller_id=binding.seller_id AND status='ACTIVE' FOR SHARE;
    IF NOT FOUND THEN RETURN NULL; END IF;
    IF session_row.completed_bouquet_id IS NOT NULL THEN
        RETURN session_row.completed_bouquet_id;
    END IF;
    IF session_row.expires_at <= clock_timestamp() THEN
        RAISE EXCEPTION 'Preorder loading session expired' USING ERRCODE = '22023';
    END IF;

    PERFORM 1 FROM ordering.web_requests WHERE id=p_request FOR UPDATE;
    PERFORM 1 FROM ordering.orders WHERE id=(SELECT order_id FROM ordering.web_requests WHERE id=p_request) FOR UPDATE;
    PERFORM 1 FROM kiosk_ops.slots WHERE id=p_slot FOR UPDATE;
    SELECT * INTO target FROM flow.preorder_load_scope(p_request,p_slot,p_actor,p_task);
    IF NOT FOUND OR target.kiosk_id <> binding.kiosk_id OR target.seller_id <> binding.seller_id
        OR target.actor_role <> binding.actor_role THEN RETURN NULL; END IF;

    IF NOT EXISTS (
        SELECT 1 FROM kiosk_ops.unlock_tokens token
        JOIN kiosk_ops.mqtt_inbox ack ON ack.cmd_id=token.cmd_id AND ack.kiosk_id=token.kiosk_id
        JOIN kiosk_ops.flower_presence p ON p.kiosk_id=token.kiosk_id
        WHERE token.cmd_id=session_row.command_id AND token.kiosk_id=binding.kiosk_id AND token.slot_id=p_slot
          AND token.status IN ('ACKED','OPENED','CLOSED')
          AND ack.event='ACK' AND ack.disposition='APPLIED' AND ack.occurred_at>=date_trunc('second',token.issued_at)
          AND p.states[target.relay_channel + 1] = 1
          AND p.observed_at > extract(epoch FROM greatest(ack.occurred_at,token.issued_at)) * 1000
          AND p.received_at >= ack.received_at
          AND p.received_at >= clock_timestamp() - interval '45 seconds'
          AND p.observed_at >= extract(epoch FROM clock_timestamp() - interval '45 seconds') * 1000
    ) THEN
        RAISE EXCEPTION 'Fresh flower reading after unlock required' USING ERRCODE = '22023';
    END IF;

    -- Generate only after authentication, replay and sensor checks, under the session lock.
    generated_qr := 'FB-' || replace(public.uuid_v7()::text, '-', '');
    IF p_task IS NULL THEN
        bouquet := flow.web_fulfill(p_request,binding.seller_id,p_actor,p_slot,generated_qr);
    ELSE
        bouquet := flow.staff_fulfill_preorder(p_task,p_request,p_actor,p_slot,generated_qr);
    END IF;
    UPDATE kiosk_ops.preorder_loading_sessions SET completed_bouquet_id=bouquet, completed_qr=generated_qr
    WHERE challenge_id=p_challenge;
    RETURN bouquet;
END;
$$;


COMMIT;
