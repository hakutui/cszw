-- 装备出售此前只接受普通装备实例（auth_ids）。客户端的出售界面同时允许勾选
-- 成长素材（万华镜 / 写镜，资产 assortment 2501）：这类素材没有实例 ID，勾选后
-- auth_ids 是空数组，数量放在 growth_equipment_info 里。
--
-- 0023 给 auth_ids_json 定的长度下限是 1，纯素材出售在写单据时会撞上那条 CHECK
-- 直接变成 500。这里把下限放开到 0，另记一列素材明细，并补一条成对约束，保证
-- 「一次出售至少动了一样东西」这个不变量没有跟着被放松掉。
--
-- 原来的 CHECK 是 0023 里的匿名内联约束，名字由 Postgres 生成。按定义体里的
-- jsonb_array_length(auth_ids_json) 反查而不是猜名字，避免不同版本命名差异。

DO $$
DECLARE
    legacy_check TEXT;
BEGIN
    SELECT conname INTO legacy_check
    FROM pg_constraint
    WHERE conrelid = 'equipment_sale_orders'::regclass
      AND contype = 'c'
      AND pg_get_constraintdef(oid) LIKE '%jsonb_array_length(auth_ids_json)%';

    IF legacy_check IS NOT NULL THEN
        EXECUTE format(
            'ALTER TABLE equipment_sale_orders DROP CONSTRAINT %I',
            legacy_check);
    END IF;
END
$$;

ALTER TABLE equipment_sale_orders
    ADD COLUMN IF NOT EXISTS growth_equipment_json JSONB NOT NULL DEFAULT '[]'::jsonb;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'ck_equipment_sale_orders_auth_ids')
    THEN
        ALTER TABLE equipment_sale_orders
            ADD CONSTRAINT ck_equipment_sale_orders_auth_ids
            CHECK (
                jsonb_typeof(auth_ids_json) = 'array' AND
                jsonb_array_length(auth_ids_json) BETWEEN 0 AND 100);
    END IF;

    -- 白名单只有 6 种成长素材，上限沿用 auth_ids 的 100 纯粹是留余量；真正的
    -- 种类约束由服务端按 PlayerAssetPolicy 的白名单逐条核验，不在这里复制一份。
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'ck_equipment_sale_orders_growth_equipment')
    THEN
        ALTER TABLE equipment_sale_orders
            ADD CONSTRAINT ck_equipment_sale_orders_growth_equipment
            CHECK (
                jsonb_typeof(growth_equipment_json) = 'array' AND
                jsonb_array_length(growth_equipment_json) BETWEEN 0 AND 100);
    END IF;

    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'ck_equipment_sale_orders_selection_not_empty')
    THEN
        ALTER TABLE equipment_sale_orders
            ADD CONSTRAINT ck_equipment_sale_orders_selection_not_empty
            CHECK (
                jsonb_array_length(auth_ids_json) +
                jsonb_array_length(growth_equipment_json) >= 1);
    END IF;
END
$$;
