SET LOCAL lock_timeout = '5s';

DO $$
DECLARE
    check_name TEXT;
BEGIN
    FOR check_name IN
        SELECT conname
        FROM pg_constraint
        WHERE conrelid = 'equipment_enhancement_v2_order_materials'::regclass
          AND contype = 'c'
          AND (
              pg_get_constraintdef(oid) LIKE '%before_level = 1%' OR
              pg_get_constraintdef(oid) LIKE '%before_exp = 0%' OR
              pg_get_constraintdef(oid) LIKE '%before_extended_count = 0%')
    LOOP
        EXECUTE format(
            'ALTER TABLE equipment_enhancement_v2_order_materials DROP CONSTRAINT %I',
            check_name);
    END LOOP;
END
$$;

ALTER TABLE equipment_enhancement_v2_order_materials
    ADD CONSTRAINT ck_enh_v2_mat_before_level CHECK (before_level > 0),
    ADD CONSTRAINT ck_enh_v2_mat_before_exp CHECK (before_exp >= 0),
    ADD CONSTRAINT ck_enh_v2_mat_before_ext_count CHECK (before_extended_count >= 0);
