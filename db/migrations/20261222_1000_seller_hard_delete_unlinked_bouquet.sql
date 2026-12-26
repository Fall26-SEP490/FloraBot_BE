BEGIN;

-- A bouquet is physically removable only before it is put into a slot or used
-- by inventory, sales, staff, quality, or preorder flows. Keep all such history.
CREATE OR REPLACE FUNCTION flow.hard_delete_unlinked_seller_bouquet(
  p_bouquet_id uuid,
  p_actor uuid
) RETURNS boolean
LANGUAGE plpgsql
AS $$
DECLARE
  v_seller uuid;
  b kiosk_ops.bouquets%ROWTYPE;
BEGIN
  IF p_bouquet_id IS NULL OR p_actor IS NULL THEN
    RAISE EXCEPTION 'BOUQUET_HARD_DELETE_INVALID_ARGUMENT' USING ERRCODE='22023';
  END IF;

  SELECT seller_id INTO v_seller
  FROM identity.users
  WHERE id=p_actor AND role='SELLER' AND status='ACTIVE'
  FOR SHARE;
  IF NOT FOUND OR v_seller IS NULL THEN
    RAISE EXCEPTION 'BOUQUET_HARD_DELETE_SELLER_REQUIRED' USING ERRCODE='42501';
  END IF;

  SELECT * INTO b FROM kiosk_ops.bouquets WHERE id=p_bouquet_id FOR UPDATE;
  IF NOT FOUND THEN RETURN false; END IF;
  IF b.seller_id IS DISTINCT FROM v_seller THEN
    RAISE EXCEPTION 'BOUQUET_HARD_DELETE_SELLER_REQUIRED' USING ERRCODE='42501';
  END IF;

  IF b.status <> 'STOCKED'
     OR EXISTS (SELECT 1 FROM kiosk_ops.slots WHERE bouquet_id=p_bouquet_id)
     OR EXISTS (SELECT 1 FROM kiosk_ops.inventory_logs WHERE bouquet_id=p_bouquet_id)
     OR EXISTS (SELECT 1 FROM ordering.order_items WHERE bouquet_id=p_bouquet_id)
     OR EXISTS (SELECT 1 FROM kiosk_ops.product_quantity_deductions WHERE bouquet_id=p_bouquet_id)
     OR EXISTS (SELECT 1 FROM kiosk_ops.staff_stock_actions WHERE bouquet_id=p_bouquet_id)
     OR EXISTS (SELECT 1 FROM kiosk_ops.slot_maintenance_sessions
                WHERE old_bouquet_id=p_bouquet_id OR new_bouquet_id=p_bouquet_id)
     OR EXISTS (SELECT 1 FROM kiosk_ops.preorder_loading_sessions WHERE completed_bouquet_id=p_bouquet_id)
     OR EXISTS (SELECT 1 FROM kiosk_ops.quality_replacements WHERE bouquet_id=p_bouquet_id) THEN
    RAISE EXCEPTION 'BOUQUET_HARD_DELETE_ALREADY_USED' USING ERRCODE='P0001';
  END IF;

  DELETE FROM kiosk_ops.bouquets WHERE id=p_bouquet_id;
  PERFORM flow.audit(p_actor,'SELLER_BOUQUET_HARD_DELETED','bouquets',p_bouquet_id,
    jsonb_build_object('productId',b.product_id,'sellerId',b.seller_id,'qrCode',b.qr_code));
  RETURN true;
END;
$$;

COMMIT;
