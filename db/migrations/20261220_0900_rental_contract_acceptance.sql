-- Existing requests have no acceptance record. Do not fabricate consent for them.
BEGIN;
ALTER TABLE kiosk_ops.rental_requests ADD COLUMN contract_acceptance jsonb;
ALTER TABLE kiosk_ops.rental_requests ADD CONSTRAINT rental_contract_owner CHECK (
 contract_acceptance IS NULL OR (
   jsonb_typeof(contract_acceptance) = 'object'
   AND contract_acceptance ?& ARRAY['acceptedBy','acceptedAt','version','fee','slots','typeName']
   AND (contract_acceptance->>'acceptedBy')::uuid IS NOT DISTINCT FROM owner_id
 ));
COMMIT;