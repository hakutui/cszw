SET LOCAL lock_timeout = '5s';

-- Native assortment 11001 is TotalWarPoint (incense), 1033 is
-- TotalWarAnotherPoint (dust). Do not rewrite balances or historical receipts.
-- Validation deliberately fails if a deployment has incompatible legacy rows.
ALTER TABLE player_kaleidoscope_assessments
    DROP CONSTRAINT player_kaleidoscope_assessments_check1,
    ADD CONSTRAINT player_kaleidoscope_assessments_currency_contract
        CHECK ((mode='raid' AND reward_assortment_type=7001 AND disposal_assortment_type=1101)
            OR (mode='totalwar' AND reward_assortment_type=11001 AND disposal_assortment_type=1033));
