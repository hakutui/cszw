SET LOCAL lock_timeout = '5s';

-- Keep the operation journal and historical receipts authoritative, including
-- imports, response repairs and deletes made by recovery/older server builds.
-- Lifetime/day summaries avoid reparsing every receipt on each shop request.
CREATE TABLE commerce_shop_purchase_lines (
    user_id bigint NOT NULL,
    source_route text NOT NULL,
    operation_id text NOT NULL,
    line_no integer NOT NULL,
    route text NOT NULL,
    kind text NOT NULL,
    event_key text NOT NULL,
    shop_item_id integer NOT NULL,
    purchase_num integer NOT NULL,
    counted_at timestamptz,
    PRIMARY KEY(user_id,source_route,operation_id,line_no)
);
CREATE INDEX ix_commerce_shop_lines_window ON commerce_shop_purchase_lines
    (user_id,route,kind,event_key,shop_item_id,counted_at) INCLUDE(purchase_num);

CREATE TABLE commerce_shop_purchase_totals (
    user_id bigint NOT NULL, route text NOT NULL, kind text NOT NULL,
    event_key text NOT NULL, shop_item_id integer NOT NULL, purchase_count bigint NOT NULL,
    PRIMARY KEY(user_id,route,kind,event_key,shop_item_id)
);
CREATE TABLE commerce_shop_purchase_days (
    user_id bigint NOT NULL, route text NOT NULL, kind text NOT NULL,
    event_key text NOT NULL, shop_item_id integer NOT NULL,
    day_start timestamptz NOT NULL, purchase_count bigint NOT NULL,
    PRIMARY KEY(user_id,route,kind,event_key,shop_item_id,day_start)
);

CREATE FUNCTION commerce_adjust_shop_count(p_user bigint,p_route text,p_kind text,p_event text,
    p_item integer,p_at timestamptz,p_delta bigint) RETURNS void LANGUAGE plpgsql AS $$
DECLARE day_utc timestamptz;
BEGIN
    INSERT INTO commerce_shop_purchase_totals VALUES(p_user,p_route,p_kind,p_event,p_item,p_delta)
    ON CONFLICT(user_id,route,kind,event_key,shop_item_id) DO UPDATE
        SET purchase_count=commerce_shop_purchase_totals.purchase_count+EXCLUDED.purchase_count;
    DELETE FROM commerce_shop_purchase_totals WHERE user_id=p_user AND route=p_route AND kind=p_kind
        AND event_key=p_event AND shop_item_id=p_item AND purchase_count=0;
    IF p_at IS NOT NULL THEN
        day_utc := date_trunc('day',p_at AT TIME ZONE 'UTC') AT TIME ZONE 'UTC';
        INSERT INTO commerce_shop_purchase_days VALUES(p_user,p_route,p_kind,p_event,p_item,day_utc,p_delta)
        ON CONFLICT(user_id,route,kind,event_key,shop_item_id,day_start) DO UPDATE
            SET purchase_count=commerce_shop_purchase_days.purchase_count+EXCLUDED.purchase_count;
        DELETE FROM commerce_shop_purchase_days WHERE user_id=p_user AND route=p_route AND kind=p_kind
            AND event_key=p_event AND shop_item_id=p_item AND day_start=day_utc AND purchase_count=0;
    END IF;
END $$;

CREATE FUNCTION commerce_shop_line_changed() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP <> 'INSERT' THEN
        PERFORM commerce_adjust_shop_count(OLD.user_id,OLD.route,OLD.kind,OLD.event_key,
            OLD.shop_item_id,OLD.counted_at,-OLD.purchase_num::bigint);
    END IF;
    IF TG_OP <> 'DELETE' THEN
        PERFORM commerce_adjust_shop_count(NEW.user_id,NEW.route,NEW.kind,NEW.event_key,
            NEW.shop_item_id,NEW.counted_at,NEW.purchase_num::bigint);
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER commerce_shop_line_changed AFTER INSERT OR UPDATE OR DELETE
    ON commerce_shop_purchase_lines FOR EACH ROW EXECUTE FUNCTION commerce_shop_line_changed();

CREATE FUNCTION commerce_operation_shop_lines(p_route text,p_response text)
RETURNS TABLE(line_no integer,route text,kind text,event_key text,shop_item_id integer,purchase_num integer)
LANGUAGE plpgsql IMMUTABLE AS $$
DECLARE response jsonb;
BEGIN
    IF p_route NOT IN ('specialized/raid_shop_buy_item','specialized/totalwar_shop_buy_item',
        'specialized/rescue_shop_buy_item','specialized/expedition_shop_buy_item',
        'ruin/shop_buy_item','shop/bulk_buy') THEN RETURN; END IF;
    response := p_response::jsonb;
    IF p_route LIKE 'specialized/%' THEN
        RETURN QUERY SELECT 1,p_route,'specialized'::text,
            COALESCE(NULLIF(response->'shop_item'->>'raid_id','0'),response->'shop_item'->>'totalwar_id',''),
            (response->'shop_item'->>'id')::integer,(response->>'purchase_num')::integer
            WHERE response->'shop_item'->>'id' IS NOT NULL;
    ELSIF p_route='ruin/shop_buy_item' THEN
        RETURN QUERY SELECT 1,p_route,
            CASE WHEN response->'event_item'->>'id' IS NOT NULL THEN 'ruin_event' ELSE 'ruin_monthly' END,
            ''::text,COALESCE(response->'event_item'->>'id',response->'shop_item'->>'id')::integer,
            (response->>'purchase_num')::integer
            WHERE COALESCE(response->'event_item'->>'id',response->'shop_item'->>'id') IS NOT NULL;
    ELSE
        RETURN QUERY SELECT ordinal::integer,'ruin/shop_buy_item'::text,'ruin_monthly'::text,''::text,
            (line->>'shop_item_id')::integer,(line->>'purchase_num')::integer
            FROM jsonb_array_elements(response->'purchased_items') WITH ORDINALITY AS lines(line,ordinal)
            WHERE (line->>'shop_item_id')::integer=940410001;
    END IF;
END $$;

CREATE FUNCTION commerce_operation_shop_changed() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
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
CREATE TRIGGER commerce_operation_shop_changed AFTER INSERT OR UPDATE OR DELETE
    ON player_operations FOR EACH ROW EXECUTE FUNCTION commerce_operation_shop_changed();

INSERT INTO commerce_shop_purchase_lines
SELECT operation.user_id,operation.route,operation.operation_id,line.line_no,line.route,line.kind,line.event_key,
    line.shop_item_id,line.purchase_num,
    CASE WHEN line.kind='specialized' THEN operation.completed_at ELSE operation.created_at END
FROM player_operations AS operation
CROSS JOIN LATERAL commerce_operation_shop_lines(operation.route,operation.response_json) AS line
WHERE operation.state='completed' AND operation.route IN
    ('specialized/raid_shop_buy_item','specialized/totalwar_shop_buy_item',
     'specialized/rescue_shop_buy_item','specialized/expedition_shop_buy_item','ruin/shop_buy_item','shop/bulk_buy');

-- Full days are compact counters. Only the two partial boundary days use the
-- indexed structured lines, preserving subsecond/05:00/month/half-event cuts.
CREATE FUNCTION commerce_shop_count_window(p_user bigint,p_route text,p_kind text,p_event text,
    p_item integer,p_since timestamptz,p_until timestamptz) RETURNS bigint LANGUAGE sql STABLE AS $$
    WITH bounds AS (SELECT
        date_trunc('day',p_since AT TIME ZONE 'UTC') AT TIME ZONE 'UTC' AS first_day,
        date_trunc('day',p_until AT TIME ZONE 'UTC') AT TIME ZONE 'UTC' AS last_day)
    SELECT COALESCE((SELECT SUM(purchase_count) FROM commerce_shop_purchase_days,bounds
        WHERE user_id=p_user AND route=p_route AND kind=p_kind AND event_key=p_event AND shop_item_id=p_item
            AND day_start>first_day AND (p_until IS NULL OR day_start<last_day)),0)::bigint
        + COALESCE((SELECT SUM(purchase_num) FROM commerce_shop_purchase_lines,bounds
        WHERE user_id=p_user AND route=p_route AND kind=p_kind AND event_key=p_event AND shop_item_id=p_item
            AND counted_at>=p_since AND counted_at<first_day+interval '24 hours'
            AND (p_until IS NULL OR counted_at<p_until)),0)::bigint
        + COALESCE((SELECT SUM(purchase_num) FROM commerce_shop_purchase_lines,bounds
        WHERE user_id=p_user AND route=p_route AND kind=p_kind AND event_key=p_event AND shop_item_id=p_item
            AND last_day>first_day AND counted_at>=last_day AND counted_at<p_until),0)::bigint;
$$;

CREATE TABLE friend_nice_sender_counts (
    receiver_user_id bigint NOT NULL, sender_user_id bigint NOT NULL, event_count bigint NOT NULL,
    PRIMARY KEY(receiver_user_id,sender_user_id)
);
-- Hold writers until both backfill and trigger installation commit; otherwise
-- an INSERT between their snapshots could be absent from the summary forever.
LOCK TABLE friend_nice_history IN SHARE ROW EXCLUSIVE MODE;
INSERT INTO friend_nice_sender_counts
SELECT receiver_user_id,sender_user_id,COUNT(*) FROM friend_nice_history GROUP BY receiver_user_id,sender_user_id;

CREATE FUNCTION commerce_adjust_nice_count(p_receiver bigint,p_sender bigint,p_delta bigint)
RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO friend_nice_sender_counts VALUES(p_receiver,p_sender,p_delta)
    ON CONFLICT(receiver_user_id,sender_user_id) DO UPDATE
        SET event_count=friend_nice_sender_counts.event_count+EXCLUDED.event_count;
    DELETE FROM friend_nice_sender_counts
        WHERE receiver_user_id=p_receiver AND sender_user_id=p_sender AND event_count=0;
END $$;
CREATE FUNCTION commerce_nice_history_changed() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP <> 'INSERT' THEN
        PERFORM commerce_adjust_nice_count(OLD.receiver_user_id,OLD.sender_user_id,-1);
    END IF;
    IF TG_OP <> 'DELETE' THEN
        PERFORM commerce_adjust_nice_count(NEW.receiver_user_id,NEW.sender_user_id,1);
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER commerce_nice_history_changed AFTER INSERT OR UPDATE OR DELETE
    ON friend_nice_history FOR EACH ROW EXECUTE FUNCTION commerce_nice_history_changed();
CREATE INDEX ix_friend_nice_sender_page ON friend_nice_history
    (receiver_user_id,sender_user_id,received_at DESC);

-- All instances, including sold/consumed mirrors, affect new-mirror ownership.
CREATE INDEX ix_player_equipments_user_equipment ON player_equipments(user_id,equipment_id);
CREATE INDEX ix_event_shop_orders_stock_window ON event_shop_orders(user_id,shop_item_id,created_at)
    INCLUDE(event_group_id,purchase_num);
