ALTER TABLE player_battle_stamina
    DROP CONSTRAINT ck_player_battle_stamina_max_stamina,
    ADD CONSTRAINT ck_player_battle_stamina_max_stamina CHECK (max_stamina BETWEEN 1 AND 762);

ALTER TABLE battle_player_growth_ledger
    DROP CONSTRAINT battle_player_growth_ledger_before_rank_check,
    -- PostgreSQL names the original two-column after_rank check this way in 0058.
    DROP CONSTRAINT battle_player_growth_ledger_check,
    DROP CONSTRAINT battle_player_growth_ledger_before_max_stamina_check,
    DROP CONSTRAINT battle_player_growth_ledger_after_max_stamina_check,
    ADD CONSTRAINT battle_player_growth_ledger_before_rank_check CHECK (before_rank BETWEEN 1 AND 999),
    ADD CONSTRAINT battle_player_growth_ledger_check CHECK (after_rank BETWEEN before_rank AND 999),
    ADD CONSTRAINT battle_player_growth_ledger_before_max_stamina_check CHECK (before_max_stamina BETWEEN 1 AND 762),
    ADD CONSTRAINT battle_player_growth_ledger_after_max_stamina_check CHECK (after_max_stamina BETWEEN 1 AND 762);
