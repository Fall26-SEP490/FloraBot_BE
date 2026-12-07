BEGIN;

-- The retrieval migration extends the customer's pickup window to 24 hours.
-- A loaded preorder owns a HELD PREORDER slot, so its slot deadline must use
-- the same timestamp. Otherwise expire_pickups can create a retrieval task
-- while the customer-facing pickup window still says that the order is valid.
UPDATE kiosk_ops.slots s
SET hold_until = w.pickup_before,
    row_version = s.row_version + 1
FROM ordering.web_requests w
JOIN ordering.orders o ON o.id = w.order_id
WHERE s.hold_order_id = o.id
  AND s.status = 'HELD'
  AND s.zone = 'PREORDER'
  AND w.kind = 'CUSTOM'
  AND w.state = 'ORDERED'
  AND o.status IN ('PAID', 'DISPENSING')
  AND w.pickup_before > public.app_now()
  AND s.hold_until IS DISTINCT FROM w.pickup_before;

COMMIT;
