-- Realigns the present-box asset whitelist with PlayerAssetPolicy.IsSupported.
--
-- 0064 froze both tables to the five assortment types that existed back then
-- (1002 free precious coin, 1101 ordinary coin, 3201 skill point, 2201 item,
-- 2501 growth equipment). The code-side whitelist has since grown two more
-- currencies that the balance table already stores and that live gameplay
-- already grants:
--
--   * 6000 AssortmentTypeID.MinigamePoint -- Koi-Koi currency, granted by
--     PostgresKoikoiStore.GrantPointsAsync, spent in the Koi-Koi shop.
--   * 5000 AssortmentTypeID.ConquestPoint -- expedition currency, granted by
--     every expedition settlement.
--
-- Scope is deliberately limited to the two currencies whose gameplay ships
-- today. The ruin/treasure assortments (10000, 10101, 10201, 2601, 2602) stay
-- out until those modes are developed, so the database whitelist remains a
-- subset of the code whitelist rather than the other way round.
--
-- Both statements are idempotent: DROP ... IF EXISTS followed by ADD in the same
-- ALTER, so re-running the migration (or applying it by hand ahead of a deploy)
-- converges on the same definition.

SET LOCAL lock_timeout = '5s';

ALTER TABLE player_present_inbox
    DROP CONSTRAINT IF EXISTS ck_player_present_inbox_supported_asset,
    ADD CONSTRAINT ck_player_present_inbox_supported_asset CHECK (
        (assortment_type IN (1002, 1101, 3201, 5000, 6000) AND asset_id = 0) OR
        (assortment_type = 2201 AND asset_id > 0) OR
        (assortment_type = 2501 AND
         asset_id IN (12001, 22001, 32001, 13001, 23001, 33001)));

