-- Purchase stock is account state; expiring a replay payload is not a refund.
-- Keep receipt repairs/deletes working, but do not remove durable stock facts
-- when the retention worker replaces only the disposable successful response.
CREATE OR REPLACE FUNCTION commerce_operation_shop_changed() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP='UPDATE' AND NEW.response_json='{"$lostflag_operation_response_expired":1}'
        AND NEW.state='completed'
        AND (OLD.user_id,OLD.route,OLD.operation_id,OLD.request_fingerprint,OLD.state,
             OLD.error_code,OLD.created_at,OLD.completed_at) IS NOT DISTINCT FROM
            (NEW.user_id,NEW.route,NEW.operation_id,NEW.request_fingerprint,NEW.state,
             NEW.error_code,NEW.created_at,NEW.completed_at)
        THEN RETURN NULL; END IF;
    IF TG_OP='UPDATE' AND (OLD.user_id,OLD.route,OLD.operation_id,OLD.state,OLD.response_json,
        OLD.created_at,OLD.completed_at) IS NOT DISTINCT FROM
        (NEW.user_id,NEW.route,NEW.operation_id,NEW.state,NEW.response_json,NEW.created_at,NEW.completed_at)
        THEN RETURN NULL; END IF;
    IF TG_OP <> 'INSERT' THEN
        DELETE FROM commerce_shop_purchase_lines
        WHERE user_id=OLD.user_id AND source_route=OLD.route AND operation_id=OLD.operation_id;
    END IF;
    IF TG_OP <> 'DELETE' AND NEW.state='completed' THEN
        INSERT INTO commerce_shop_purchase_lines
        SELECT NEW.user_id,NEW.route,NEW.operation_id,line.line_no,line.route,line.kind,line.event_key,
            line.shop_item_id,line.purchase_num,
            CASE WHEN line.kind='specialized' THEN NEW.completed_at ELSE NEW.created_at END
        FROM commerce_operation_shop_lines(NEW.route,NEW.response_json) AS line;
    END IF;
    RETURN NULL;
END $$;
