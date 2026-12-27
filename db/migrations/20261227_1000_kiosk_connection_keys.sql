BEGIN;

ALTER TABLE kiosk_ops.kiosks ADD COLUMN api_key_protected text;

COMMENT ON COLUMN kiosk_ops.kiosks.api_key_protected IS
  'Data Protection ciphertext for the current kiosk screen API key. Legacy hash-only keys remain NULL.';

COMMIT;
