BEGIN;

-- A quote can change the quantity of requested accessories within current stock.
CREATE OR REPLACE FUNCTION flow.snapshot_preorder_accessories(
  p_items jsonb, p_kiosk uuid, p_seller uuid, p_requested jsonb DEFAULT NULL,
  p_include_price boolean DEFAULT false
) RETURNS jsonb LANGUAGE plpgsql AS $$
DECLARE
  v_selection jsonb;
  v_item jsonb;
  v_id uuid;
  v_qty integer;
  v_name text;
  v_price bigint;
  v_stock integer;
  v_line_total numeric;
  v_output jsonb := '[]'::jsonb;
BEGIN
  v_selection := flow.normalize_preorder_accessory_selection(p_items);
  FOR v_item IN SELECT value FROM jsonb_array_elements(v_selection) AS rows(value) LOOP
    v_id := (v_item->>'accessoryId')::uuid;
    v_qty := (v_item->>'quantity')::integer;

    IF p_requested IS NOT NULL AND NOT EXISTS (
      SELECT 1 FROM jsonb_array_elements(p_requested) AS requested(value)
      WHERE requested.value->>'accessoryId' = v_id::text
    ) THEN
      RAISE EXCEPTION 'Chỉ được báo giá phụ kiện khách đã yêu cầu' USING ERRCODE = 'P0001';
    END IF;

    SELECT a.name, a.price, a.stock_quantity
      INTO v_name, v_price, v_stock
    FROM kiosk_ops.accessories a
    WHERE a.id = v_id AND (a.kiosk_id IS NULL OR a.kiosk_id = p_kiosk) AND a.seller_id = p_seller AND a.status = 'ACTIVE'
    FOR SHARE;
    IF NOT FOUND THEN
      RAISE EXCEPTION 'Phụ kiện không thuộc shop hoặc đã ngừng bán' USING ERRCODE = 'P0001';
    END IF;
    IF v_stock < v_qty THEN
      RAISE EXCEPTION 'Phụ kiện không còn đủ tồn để báo giá' USING ERRCODE = 'P0001';
    END IF;

    IF p_include_price THEN
      v_line_total := v_price::numeric * v_qty;
      IF v_line_total > 100000000 THEN
        RAISE EXCEPTION 'Thành tiền phụ kiện vượt giới hạn đơn hàng' USING ERRCODE = 'P0001';
      END IF;
      v_output := v_output || jsonb_build_array(jsonb_build_object(
        'accessoryId', v_id, 'name', v_name, 'quantity', v_qty,
        'unitPrice', v_price, 'lineTotal', v_line_total::bigint));
    ELSE
      v_output := v_output || jsonb_build_array(jsonb_build_object(
        'accessoryId', v_id, 'name', v_name, 'quantity', v_qty));
    END IF;
  END LOOP;
  RETURN v_output;
END;
$$;

COMMIT;
