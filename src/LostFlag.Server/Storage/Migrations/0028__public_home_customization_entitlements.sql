-- Existing players may have been marked as seeded before the public
-- customization catalog was expanded. Backfill the verified compatibility
-- directory once so every account can see the same public media options.
-- The ranges are the approved 7.4.0 local catalog: 117 backgrounds and 119
-- BGMs; 17000002 is not a client-resolvable BGM and must remain excluded.
INSERT INTO player_home_background_entitlements (user_id, item_id)
SELECT player.user_id, media.item_id
FROM players AS player
CROSS JOIN generate_series(16000001, 16000117) AS media (item_id)
ON CONFLICT (user_id, item_id) DO NOTHING;

INSERT INTO player_home_bgm_entitlements (user_id, item_id)
SELECT player.user_id, media.item_id
FROM players AS player
CROSS JOIN generate_series(17000001, 17000120) AS media (item_id)
WHERE media.item_id <> 17000002
ON CONFLICT (user_id, item_id) DO NOTHING;

-- Keep the seed markers complete for players created by an older schema or
-- imported without the marker. The entitlement rows above are authoritative.
INSERT INTO player_home_background_entitlement_seed_state (user_id)
SELECT user_id
FROM players
ON CONFLICT (user_id) DO NOTHING;

INSERT INTO player_home_bgm_entitlement_seed_state (user_id)
SELECT user_id
FROM players
ON CONFLICT (user_id) DO NOTHING;
