WITH business_clock AS (
    SELECT (
        (CURRENT_TIMESTAMP AT TIME ZONE 'Asia/Tokyo') - INTERVAL '4 hours'
    )::date AS business_date
),
current_week AS (
    SELECT (
        business_date - (EXTRACT(ISODOW FROM business_date)::integer - 1)
    )::date AS scope_date
    FROM business_clock
),
legacy_limits AS (
    DELETE FROM normal_shop_purchase_limits
    WHERE catalog_version = 'alpha-v1'
      AND shop_category = 1
      AND scope_date = DATE '2000-01-01'
    RETURNING
        user_id,
        catalog_version,
        shop_category,
        shop_item_id,
        purchase_count,
        last_purchase_at,
        updated_at
)
INSERT INTO normal_shop_purchase_limits (
    user_id,
    catalog_version,
    shop_category,
    scope_date,
    shop_item_id,
    purchase_count,
    last_purchase_at,
    updated_at
)
SELECT
    legacy.user_id,
    legacy.catalog_version,
    legacy.shop_category,
    current_week.scope_date,
    legacy.shop_item_id,
    legacy.purchase_count,
    legacy.last_purchase_at,
    legacy.updated_at
FROM legacy_limits AS legacy
CROSS JOIN current_week
ON CONFLICT (user_id, catalog_version, shop_category, scope_date, shop_item_id)
DO UPDATE SET
    purchase_count = LEAST(
        2147483647,
        normal_shop_purchase_limits.purchase_count::bigint + EXCLUDED.purchase_count::bigint
    )::integer,
    last_purchase_at = CASE
        WHEN normal_shop_purchase_limits.last_purchase_at IS NULL
            THEN EXCLUDED.last_purchase_at
        WHEN EXCLUDED.last_purchase_at IS NULL
            THEN normal_shop_purchase_limits.last_purchase_at
        ELSE GREATEST(
            normal_shop_purchase_limits.last_purchase_at,
            EXCLUDED.last_purchase_at
        )
    END,
    updated_at = GREATEST(
        normal_shop_purchase_limits.updated_at,
        EXCLUDED.updated_at
    );
