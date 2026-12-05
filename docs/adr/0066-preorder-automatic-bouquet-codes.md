# 0066 - Server-owned preorder bouquet codes

Preorder loading creates an `FB-` code using `uuid_v7()` in the database transaction,
after locking the loading session and checking actor scope, unlock evidence and
fresh flower telemetry. Retrying a completed session returns its existing bouquet
without generating another code or consuming stock twice.

Seller and Staff fulfillment requests only need the slot and loading access ID.
The optional legacy `qrCode` field is accepted but ignored. Existing bouquet codes
and read endpoints remain intact. Web and Mobile remove code inputs and local generation.

Apply `20261205_preorder_automatic_bouquet_codes.sql` before deploying the updated
API, then release Web and Mobile. No database migration is executed by this change.
Pickup OTP, door authorization, sensor requirements and tenant checks remain in effect.
