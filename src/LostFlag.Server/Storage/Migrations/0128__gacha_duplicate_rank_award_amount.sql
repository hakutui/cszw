SET LOCAL lock_timeout = '5s';

-- Preserve historical one-item conversions while allowing the catalog-rank
-- common-material awards. Characters and mirrors still award exactly one.
ALTER TABLE normal_gacha_alpha_prize_ledger
    DROP CONSTRAINT normal_gacha_alpha_prize_ledger_award_amount_check,
    ADD CONSTRAINT normal_gacha_alpha_prize_ledger_award_amount_check
        CHECK (
            award_amount = 1 OR
            (prize_kind = 'duplicate_segment' AND award_any_type = 2201 AND
             award_any_id = 2000001 AND award_amount IN (5, 40)));
