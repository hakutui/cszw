using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

/// <summary>
/// The three ruin inventories the client reads out of CommonResponseDataBase. Counts come from
/// <c>player_asset_balances</c>, the per-asset state from the 0117 tables, and the two sources are
/// joined here — so these tests pin the join, not either store.
/// </summary>
public sealed class RuinInventoryProtocolProjectionTests
{
    private static readonly DateTimeOffset Fallback =
        new(2026, 4, 23, 13, 59, 59, TimeSpan.FromHours(9));
    private static readonly DateTimeOffset Granted =
        new(2026, 3, 1, 10, 30, 0, TimeSpan.FromHours(9));

    private static PlayerAssetBalances Assets(params PlayerAssetRuinBalance[] ruinAssets) =>
        PlayerAssetBalances.Empty with { RuinAssets = ruinAssets };

    [Fact]
    public void SynonymsAreEmptyWithoutRuinAssets()
    {
        var synonyms = RuinInventoryProtocolProjection.BuildUserSynonyms(
            PlayerAssetBalances.Empty,
            PlayerRuinInventoryState.Empty,
            Fallback);

        Assert.Empty(synonyms);
    }

    [Fact]
    public void SynonymsCarryTheRecordedStatusAndGrantTime()
    {
        var state = new PlayerRuinInventoryState(
            new Dictionary<long, PlayerSynonymState> { [4001] = new(0, Granted) },
            new Dictionary<long, PlayerTreasureState>(),
            new Dictionary<long, PlayerArtifactModuleState>());

        var synonyms = RuinInventoryProtocolProjection.BuildUserSynonyms(
            Assets(new PlayerAssetRuinBalance(2602, 4001, 1)),
            state,
            Fallback);

        var only = Assert.Single(synonyms);
        Assert.Equal("4001", only!["synonym_id"]!.GetValue<string>());
        Assert.Equal("1", only["status"]!.GetValue<string>());
        Assert.Equal("2026-03-01 10:30:00", only["got_time"]!.GetValue<string>());
    }

    /// <summary>
    /// A player who earned synonyms before the state tables existed has a balance row but no state
    /// row. The synonym must still be listed, with the caller's clock standing in for got_time.
    /// </summary>
    [Fact]
    public void SynonymsWithoutAStateRowFallBackToTheSuppliedClock()
    {
        var synonyms = RuinInventoryProtocolProjection.BuildUserSynonyms(
            Assets(new PlayerAssetRuinBalance(2602, 4001, 1)),
            PlayerRuinInventoryState.Empty,
            Fallback);

        var only = Assert.Single(synonyms);
        Assert.Equal("1", only!["status"]!.GetValue<string>());
        Assert.Equal("2026-04-23 13:59:59", only["got_time"]!.GetValue<string>());
    }

    /// <summary>
    /// 2601 is the bare synonym a treasure yields and 2602 the ruin drop that also unlocks a slot.
    /// Both name the same synonym, and UserSynonymResponseData has no count field, so holding both
    /// forms still produces exactly one entry.
    /// </summary>
    [Fact]
    public void SynonymsMergeTheBareAndSlotUnlockAssortments()
    {
        var synonyms = RuinInventoryProtocolProjection.BuildUserSynonyms(
            Assets(new(2601, 4001, 1), new(2602, 4001, 3)),
            PlayerRuinInventoryState.Empty,
            Fallback);

        var only = Assert.Single(synonyms);
        Assert.Equal("4001", only!["synonym_id"]!.GetValue<string>());
    }

    [Fact]
    public void SynonymsAreSortedAndIgnoreForeignAssortments()
    {
        var synonyms = RuinInventoryProtocolProjection.BuildUserSynonyms(
            Assets(
                new(2602, 4003, 1),
                new(10101, 4002, 1),
                new(2601, 4001, 1),
                new(10201, 4004, 1),
                new(10000, 0, 500)),
            PlayerRuinInventoryState.Empty,
            Fallback);

        Assert.Equal(
            ["4001", "4003"],
            synonyms.Select(node => node!["synonym_id"]!.GetValue<string>()));
    }

    [Fact]
    public void TreasuresPublishTheOwnedStock()
    {
        var treasures = RuinInventoryProtocolProjection.BuildUserTreasures(
            Assets(new(10201, 100010, 4), new(10201, 100004, 1)));

        Assert.Equal(
            [("100004", "1"), ("100010", "4")],
            treasures.Select(node => (
                node!["treasure_id"]!.GetValue<string>(),
                node["item_num"]!.GetValue<string>())));
    }

    [Fact]
    public void TreasuresIncludeExplicitZeroForPreviouslyOwnedIdsWithoutDuplicatingCurrentStock()
    {
        var treasures = RuinInventoryProtocolProjection.BuildUserTreasures(
            Assets(new(10201, 278101, 0), new(10201, 292101, 2)),
            [278101, 292101, 278101, 100001]);

        Assert.Equal(
            [("100001", "0"), ("278101", "0"), ("292101", "2")],
            treasures.Select(node => (
                node!["treasure_id"]!.GetValue<string>(),
                node["item_num"]!.GetValue<string>())));
    }

    [Fact]
    public void TreasuresIgnoreForeignAssortments()
    {
        var treasures = RuinInventoryProtocolProjection.BuildUserTreasures(
            Assets(new(2602, 4001, 1), new(10101, 5001, 2), new(10000, 0, 700)));

        Assert.Empty(treasures);
    }

    [Fact]
    public void ArtifactModulesReportStockFromBalancesAndLevelFromState()
    {
        var state = new PlayerRuinInventoryState(
            new Dictionary<long, PlayerSynonymState>(),
            new Dictionary<long, PlayerTreasureState>(),
            new Dictionary<long, PlayerArtifactModuleState> { [5001] = new(7, Granted) });

        var modules = RuinInventoryProtocolProjection.BuildUserArtifactModules(
            Assets(new PlayerAssetRuinBalance(10101, 5001, 12)),
            state);

        var only = Assert.Single(modules);
        Assert.Equal("5001", only!["artifact_module_id"]!.GetValue<string>());
        Assert.Equal("12", only["stock_num"]!.GetValue<string>());
        Assert.Equal("7", only["current_level"]!.GetValue<string>());
    }

    /// <summary>A module that was never activated is owned at level 0, not missing.</summary>
    [Fact]
    public void ArtifactModulesWithoutAStateRowReportLevelZero()
    {
        var modules = RuinInventoryProtocolProjection.BuildUserArtifactModules(
            Assets(new PlayerAssetRuinBalance(10101, 5001, 2)),
            PlayerRuinInventoryState.Empty);

        var only = Assert.Single(modules);
        Assert.Equal("2", only!["stock_num"]!.GetValue<string>());
        Assert.Equal("0", only["current_level"]!.GetValue<string>());
    }

    [Fact]
    public void ArtifactModulesAreSortedAndIgnoreForeignAssortments()
    {
        var modules = RuinInventoryProtocolProjection.BuildUserArtifactModules(
            Assets(new(10101, 5003, 1), new(10201, 5002, 1), new(10101, 5001, 1)),
            PlayerRuinInventoryState.Empty);

        Assert.Equal(
            ["5001", "5003"],
            modules.Select(node => node!["artifact_module_id"]!.GetValue<string>()));
    }

    /// <summary>
    /// PlayerAssetPolicy already drops exhausted rows, but a state row can outlive the balance —
    /// spending the last copy must remove the entry rather than list a zero-count asset.
    /// </summary>
    /// <remarks>
    /// Artifact modules are the exception, because their state row carries an activation level the
    /// balance cannot express. See <see cref="ActivatedArtifactModulesSurviveTheirLastSpareCopy"/>.
    /// </remarks>
    [Fact]
    public void ExhaustedBalancesAreOmittedFromEveryList()
    {
        var state = new PlayerRuinInventoryState(
            new Dictionary<long, PlayerSynonymState> { [4001] = new(0, Granted) },
            new Dictionary<long, PlayerTreasureState> { [100004] = new(Granted) },
            new Dictionary<long, PlayerArtifactModuleState> { [5001] = new(0, Granted) });
        var assets = Assets(new(2602, 4001, 0), new(10201, 100004, 0), new(10101, 5001, 0));

        Assert.Empty(RuinInventoryProtocolProjection.BuildUserSynonyms(assets, state, Fallback));
        Assert.Empty(RuinInventoryProtocolProjection.BuildUserTreasures(assets));
        Assert.Empty(RuinInventoryProtocolProjection.BuildUserArtifactModules(assets, state));
    }

    /// <summary>
    /// Upgrading a module spends its duplicate copies, so a heavily upgraded module legitimately
    /// reaches stock 0 while staying activated. It has to keep being listed: the client builds one
    /// UserExplorationSkillData per entry and reads IsActivate off it, so dropping the entry would
    /// deactivate exactly the modules the player invested the most in.
    /// </summary>
    [Fact]
    public void ActivatedArtifactModulesSurviveTheirLastSpareCopy()
    {
        var state = new PlayerRuinInventoryState(
            new Dictionary<long, PlayerSynonymState>(),
            new Dictionary<long, PlayerTreasureState>(),
            new Dictionary<long, PlayerArtifactModuleState>
            {
                [5001] = new(7, Granted),
                [5003] = new(0, Granted)
            });

        var modules = RuinInventoryProtocolProjection.BuildUserArtifactModules(
            Assets(new(10101, 5002, 4), new(10101, 5003, 0)),
            state);

        // 5001 is spent but activated, 5002 has stock, 5003 is neither — so it stays out.
        Assert.Equal(
            [("5001", "0", "7"), ("5002", "4", "0")],
            modules.Select(node => (
                node!["artifact_module_id"]!.GetValue<string>(),
                node["stock_num"]!.GetValue<string>(),
                node["current_level"]!.GetValue<string>())));
    }

    /// <summary>
    /// got_time shares running_user_ruins' JST wall-clock format; the client parses both with the
    /// same DateTime.Parse, so a UTC timestamp would be read an hour off in Japan.
    /// </summary>
    [Fact]
    public void GrantTimesAreFormattedInJapanStandardTime()
    {
        var state = new PlayerRuinInventoryState(
            new Dictionary<long, PlayerSynonymState>
            {
                [4001] = new(0, new DateTimeOffset(2026, 3, 1, 1, 30, 0, TimeSpan.Zero))
            },
            new Dictionary<long, PlayerTreasureState>(),
            new Dictionary<long, PlayerArtifactModuleState>());

        var synonyms = RuinInventoryProtocolProjection.BuildUserSynonyms(
            Assets(new PlayerAssetRuinBalance(2602, 4001, 1)),
            state,
            Fallback);

        Assert.Equal("2026-03-01 10:30:00", synonyms[0]!["got_time"]!.GetValue<string>());
    }
}
