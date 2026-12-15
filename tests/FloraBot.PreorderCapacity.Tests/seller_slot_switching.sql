-- Run only against a migrated test database with the standard seed.
BEGIN;
DO $test$
DECLARE
  v_seller uuid := gen_random_uuid();
  v_sellerUser uuid := gen_random_uuid();
  v_customerUser uuid := gen_random_uuid();
  v_kiosk uuid := gen_random_uuid();
  v_product uuid := gen_random_uuid();
  v_sub uuid := gen_random_uuid();
  v_payment uuid := gen_random_uuid();
  v_first uuid := gen_random_uuid();
  v_second uuid := gen_random_uuid();
  v_request uuid := gen_random_uuid();
  v_pickup timestamptz := now()+interval '5 hours';
  v_order uuid;
  rev text;
BEGIN
  -- 1. Insert seller
  INSERT INTO identity.sellers(id, shop_name, phone, address, status, package_id, package_expires_at, bank_name, bank_holder, bank_account_no_enc, created_at, updated_at)
  VALUES(v_seller, 'Cap Shop ' || replace(v_seller::text, '-', ''), '0912345678', '123 Address', 'ACTIVE', '20000000-0000-0000-0000-00000000000a', CURRENT_DATE + 30, 'Vietcombank', 'TEST SELLER', 'enc:v1:test', public.app_now(), public.app_now())
  ON CONFLICT (id) DO NOTHING;

  -- 2. Insert seller user
  INSERT INTO identity.users(id, email, password_hash, full_name, role, status, seller_id, created_at, updated_at)
  VALUES(v_sellerUser, replace(v_sellerUser::text, '-', '') || 'v_test.local', '!hash', 'Seller User', 'SELLER', 'ACTIVE', v_seller, public.app_now(), public.app_now())
  ON CONFLICT (id) DO NOTHING;

  -- 3. Insert customer user
  INSERT INTO identity.users(id, email, password_hash, full_name, role, status, seller_id, created_at, updated_at)
  VALUES(v_customerUser, replace(v_customerUser::text, '-', '') || 'v_test.local', '!hash', 'Customer User', 'CUSTOMER', 'ACTIVE', NULL, public.app_now(), public.app_now())
  ON CONFLICT (id) DO NOTHING;

  -- 4. Insert active flower product
  INSERT INTO catalog.flower_products(id, seller_id, name, price, shelf_life_hours, status, created_at, updated_at, quantity)
  VALUES(v_product, v_seller, 'Cap Product', 50000, 48, 'ACTIVE', public.app_now(), public.app_now(), 10)
  ON CONFLICT (id) DO NOTHING;

  -- 5. Insert kiosk with location and seller (if activeLease)
  INSERT INTO kiosk_ops.kiosks(id, code, name, address, region, hardware_id, mqtt_client_id, latitude, longitude, status, seller_id, created_at, updated_at)
  VALUES(v_kiosk, 'K-' || replace(v_kiosk::text, '-', ''), 'Capacity Kiosk', '123 Test Street', 'HCM', 'HW-' || replace(v_kiosk::text, '-', ''), 'MQTT-' || replace(v_kiosk::text, '-', ''), 10.762622, 106.660172, 'ONLINE', CASE WHEN true THEN v_seller ELSE NULL END, public.app_now(), public.app_now())
  ON CONFLICT (id) DO NOTHING;
  -- 6. Insert subscription FIRST with payment_id = NULL
  INSERT INTO identity.subscriptions(id, seller_id, package_id, kiosk_id, period_from, period_to, price, status, payment_id, created_at, updated_at)
  VALUES(v_sub, v_seller, '20000000-0000-0000-0000-00000000000a', v_kiosk, CURRENT_DATE - 10, CURRENT_DATE + 30, 400000, 'PENDING_PAYMENT', NULL, public.app_now(), public.app_now())
  ON CONFLICT (id) DO NOTHING;

  -- 7. Insert payment with subscription_id = v_sub
  INSERT INTO payment.payments(id, kind, purpose, subscription_id, gateway, idempotency_key, amount, status, paid_at, created_at, updated_at)
  VALUES(v_payment, 'CHARGE', 'SUBSCRIPTION', v_sub, 'PAYOS', 'sub-pay-' || replace(v_sub::text, '-', ''), 400000, 'SUCCEEDED', public.app_now(), public.app_now(), public.app_now())
  ON CONFLICT (id) DO NOTHING;

  -- 8. Update subscription to ACTIVE
  UPDATE identity.subscriptions
  SET payment_id = v_payment, status = 'ACTIVE', updated_at = public.app_now()
  WHERE id = v_sub;
  INSERT INTO kiosk_ops.slots(id, kiosk_id, slot_code, relay_channel, status, current_seller_id, zone, row_version, created_at, updated_at)
  VALUES(v_first, v_kiosk, 'P0' || 1, 1, 'RENTED_EMPTY', v_seller, 'PREORDER', 1, public.app_now(), public.app_now())
  ON CONFLICT (id) DO NOTHING;

  INSERT INTO kiosk_ops.slot_assignments(slot_id, seller_id, assigned_by, assigned_at, status)
  VALUES(v_first, v_seller, v_sellerUser, public.app_now(), 'ACTIVE')
  ON CONFLICT DO NOTHING;
  INSERT INTO kiosk_ops.slots(id, kiosk_id, slot_code, relay_channel, status, current_seller_id, zone, row_version, created_at, updated_at)
  VALUES(v_second, v_kiosk, 'P0' || 2, 2, 'RENTED_EMPTY', v_seller, 'PREORDER', 1, public.app_now(), public.app_now())
  ON CONFLICT (id) DO NOTHING;

  INSERT INTO kiosk_ops.slot_assignments(slot_id, seller_id, assigned_by, assigned_at, status)
  VALUES(v_second, v_seller, v_sellerUser, public.app_now(), 'ACTIVE')
  ON CONFLICT DO NOTHING;
  UPDATE kiosk_ops.kiosks SET last_heartbeat_at=now() WHERE id=v_kiosk;
  INSERT INTO kiosk_ops.slot_sensor_capabilities(slot_id,kiosk_id,relay_channel,enabled,presence_verified,door_verified)
    SELECT id,kiosk_id,relay_channel,true,true,true FROM kiosk_ops.slots WHERE kiosk_id=v_kiosk;
  INSERT INTO kiosk_ops.flower_presence(kiosk_id,event_id,observed_at,states,door_states)
    VALUES(v_kiosk,gen_random_uuid(),(extract(epoch FROM now())*1000)::bigint,ARRAY[0,1,0,0],ARRAY[1,1,1,1]);
  rev:=flow.seller_layout(v_sellerUser,v_kiosk)->>'revision';
  BEGIN
    PERFORM flow.apply_seller_layout(v_sellerUser,v_kiosk,ARRAY[v_first],'WALK_IN',rev);
    ASSERT false,'sensor detected flowers';
  EXCEPTION WHEN raise_exception THEN NULL;
  END;
  UPDATE kiosk_ops.flower_presence SET states[2]=0 WHERE kiosk_id=v_kiosk;
  PERFORM flow.web_request(v_request,v_customerUser,'CUSTOM',v_product,v_kiosk,NULL::uuid,v_pickup,'Please prepare a nice bouquet');
  PERFORM flow.web_request(gen_random_uuid(),v_customerUser,'CUSTOM',v_product,v_kiosk,NULL::uuid,v_pickup+interval '1 hour','Another bouquet for later');
  PERFORM flow.web_quote(v_request,v_seller,v_sellerUser,50000::bigint,v_pickup,'Ready for you');
  v_order:=flow.web_accept(v_request,v_customerUser,50000::bigint,v_pickup,'Ready for you',(SELECT quote_version FROM ordering.web_requests WHERE id=v_request));
  ASSERT flow.unloaded_preorders(v_kiosk)=1;
  rev:=flow.seller_layout(v_sellerUser,v_kiosk)->>'revision';
  BEGIN
    PERFORM flow.apply_seller_layout(v_customerUser,v_kiosk,ARRAY[v_first],'WALK_IN',rev);
    ASSERT false,'wrong role';
  EXCEPTION WHEN insufficient_privilege THEN NULL;
  END;
  BEGIN
    PERFORM flow.apply_seller_layout(v_sellerUser,v_kiosk,ARRAY[v_first,v_first],'WALK_IN',rev);
    ASSERT false,'duplicate';
  EXCEPTION WHEN raise_exception THEN NULL;
  END;
  PERFORM flow.apply_seller_layout(v_sellerUser,v_kiosk,ARRAY[v_first,v_second],'WALK_IN',rev);
  ASSERT NOT EXISTS (SELECT FROM screen.v_web_catalog WHERE product_id=v_product);
  ASSERT EXISTS (SELECT FROM ordering.orders WHERE id=v_order AND status='AWAITING_PAYMENT');
  BEGIN
    PERFORM flow.apply_seller_layout(v_sellerUser,v_kiosk,ARRAY[v_first],'PREORDER',rev);
    ASSERT false,'stale revision';
  EXCEPTION WHEN raise_exception THEN NULL;
  END;
  BEGIN
    PERFORM flow.web_request(gen_random_uuid(),v_customerUser,'CUSTOM',v_product,v_kiosk,NULL::uuid,v_pickup,'Please prepare another bouquet');
    ASSERT false,'new request when walk-in only';
  EXCEPTION WHEN raise_exception THEN NULL;
  END;
  BEGIN
    PERFORM flow.web_quote((SELECT id FROM ordering.web_requests WHERE kiosk_id=v_kiosk AND state='REQUESTED'),v_seller,v_sellerUser,50000::bigint,v_pickup+interval '1 hour','Ready for you');
    ASSERT false,'new quote when walk-in only';
  EXCEPTION WHEN raise_exception THEN NULL;
  END;
  UPDATE payment.payments SET status='SUCCEEDED', paid_at=now(), gateway_txn_id='test-'||v_order::text WHERE checkout_id=(SELECT checkout_id FROM ordering.orders WHERE id=v_order) AND kind='CHARGE';
  UPDATE ordering.orders SET status='PAID' WHERE id=v_order;
  ASSERT NOT EXISTS (SELECT FROM flow.preorder_load_scope(v_request,v_second,v_sellerUser,NULL));
  ASSERT flow.unloaded_preorders(v_kiosk)=1;
  UPDATE kiosk_ops.slots SET status='LOCKED' WHERE id=v_first;
  BEGIN
    UPDATE kiosk_ops.slots SET status='LOCKED' WHERE id=v_second;
    ASSERT false,'last space';
  EXCEPTION WHEN raise_exception THEN NULL;
  END;
  rev:=flow.seller_layout(v_sellerUser,v_kiosk)->>'revision';
  BEGIN
    PERFORM flow.apply_seller_layout(v_sellerUser,v_kiosk,ARRAY[v_first,v_second],'PREORDER',rev);
    ASSERT false,'locked slot';
  EXCEPTION WHEN raise_exception THEN NULL;
  END;
  PERFORM flow.apply_seller_layout(v_sellerUser,v_kiosk,ARRAY[v_second],'PREORDER',rev);
  ASSERT EXISTS (SELECT FROM flow.preorder_load_scope(v_request,v_second,v_sellerUser,NULL));
  ASSERT EXISTS (SELECT FROM screen.v_web_catalog WHERE product_id=v_product);
  ASSERT (SELECT status_code='CAPACITY_EXHAUSTED' FROM flow.get_kiosk_preorder_availability(v_kiosk));
  UPDATE kiosk_ops.slots SET status='RENTED_EMPTY' WHERE id=v_first;
  rev:=flow.seller_layout(v_sellerUser,v_kiosk)->>'revision';
  PERFORM flow.apply_seller_layout(v_sellerUser,v_kiosk,ARRAY[v_first],'PREORDER',rev);
  ASSERT (SELECT available_capacity=1 FROM flow.get_kiosk_preorder_availability(v_kiosk));
END $test$;
ROLLBACK;
