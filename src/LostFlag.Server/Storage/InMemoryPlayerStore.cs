using System.Collections.Concurrent;
using LostFlag.Server.Configuration;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Storage;

public sealed class InMemoryPlayerStore(
    IOptions<LostFlagOptions>? optionsAccessor = null,
    IOptions<HomeCustomizationOptions>? homeCustomizationOptionsAccessor = null,
    Func<long, CancellationToken, Task<PlayerAssetBalances>>? profileItemAssetsReader = null) :
    IPlayerStore,
    IInMemoryPlayerSessionGate,
    IInMemoryPlayerMutationSessionGate
{
    private readonly object sessionSync = new();
    private readonly ConcurrentDictionary<long, PlayerRecord> playersById = new();
    private readonly ConcurrentDictionary<string, Lazy<long>> idsByDevice =
        new(StringComparer.Ordinal);
    private readonly TutorialRunMode tutorialRunMode =
        optionsAccessor?.Value.TutorialMode ?? TutorialRunMode.Restoration;
    private readonly int initialIntroductionCheckpoint =
        optionsAccessor?.Value.InitialIntroductionCheckpoint ??
        TutorialProgression.RestorationInitialCheckpoint;
    private readonly int[] initialHomeBackgroundEntitlementItemIds =
        homeCustomizationOptionsAccessor?.Value.GetInitialBackgroundItemIds() ??
        HomeCustomizationOptions.GetSafeInitialBackgroundItemIds(null);
    private readonly int[] initialHomeBgmEntitlementItemIds =
        homeCustomizationOptionsAccessor?.Value.GetInitialBgmItemIds() ??
        HomeCustomizationOptions.GetSafeInitialBgmItemIds(null);
    private long nextUserId = 100000000;

    public string ProviderName => "InMemory";

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task<PlayerRecord> GetOrCreatePendingAsync(
        string deviceUuid,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var lazyId = idsByDevice.GetOrAdd(
            deviceUuid,
            uuid => new Lazy<long>(
                () =>
                {
                    var userId = Interlocked.Increment(ref nextUserId);
                    playersById[userId] = NewPlayer(userId, uuid);
                    return userId;
                },
                LazyThreadSafetyMode.ExecutionAndPublication));
        while (true)
        {
            var current = playersById[lazyId.Value];
            var repaired = RepairHomeCustomization(current);
            if (playersById.TryUpdate(lazyId.Value, repaired, current))
            {
                return Task.FromResult(repaired);
            }
        }
    }

    public async Task<PlayerRecord?> GetByDeviceUuidAsync(
        string deviceUuid,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var player = idsByDevice.TryGetValue(deviceUuid, out var lazyId) &&
                     playersById.TryGetValue(lazyId.Value, out var stored)
            ? stored
            : null;
        return await AttachProfileCharacterItemsAsync(player, cancellationToken);
    }

    public async Task<PlayerRecord?> GetByUserIdAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        playersById.TryGetValue(userId, out var player);
        return await AttachProfileCharacterItemsAsync(player, cancellationToken);
    }

    public Task<string?> GetUserNameAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(playersById.TryGetValue(userId, out var player) ? player.UserName : null);
    }

    public async Task<PlayerRecord?> GetAuthorizedAsync(
        long userId,
        string accessToken,
        string sessionId,
        bool requireSessionId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!playersById.TryGetValue(userId, out var player) ||
            !string.Equals(player.AccessToken, accessToken, StringComparison.Ordinal) ||
            (requireSessionId &&
             (string.IsNullOrEmpty(sessionId) ||
              string.IsNullOrEmpty(player.SessionId) ||
              !string.Equals(player.SessionId, sessionId, StringComparison.Ordinal))))
        {
            return null;
        }

        return await AttachProfileCharacterItemsAsync(player, cancellationToken);
    }

    public Task<PlayerRecord?> MarkCreatedAsync(
        long userId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrEmpty(accessToken))
        {
            return Task.FromResult<PlayerRecord?>(null);
        }

        lock (sessionSync)
        {
            if (!playersById.TryGetValue(userId, out var current) ||
                !string.Equals(current.AccessToken, accessToken, StringComparison.Ordinal))
            {
                return Task.FromResult<PlayerRecord?>(null);
            }

            var updated = current with { IsCreated = true };
            playersById[userId] = updated;
            return Task.FromResult<PlayerRecord?>(updated);
        }
    }

    public async Task<PlayerRecord> LoginAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PlayerRecord updated;
        lock (sessionSync)
        {
            var now = DateTimeOffset.UtcNow;
            updated = playersById.AddOrUpdate(
                userId,
                _ => throw new KeyNotFoundException($"Player {userId} does not exist."),
                (_, current) => RepairHomeCustomization(current) with
                {
                    IsCreated = true,
                    AccessToken = CredentialGenerator.AccessToken(),
                    SessionId = CredentialGenerator.SessionId(),
                    TotalLoginCount = current.TotalLoginCount + 1,
                    LastLoginAt = now
                });
        }

        return (await AttachProfileCharacterItemsAsync(updated, cancellationToken))!;
    }

    public Task<PlayerRecord?> RevokeGameSessionAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sessionSync)
        {
            if (!playersById.TryGetValue(userId, out var current))
            {
                return Task.FromResult<PlayerRecord?>(null);
            }

            var updated = current with
            {
                AccessToken = CredentialGenerator.AccessToken(),
                SessionId = string.Empty
            };
            playersById[userId] = updated;
            return Task.FromResult<PlayerRecord?>(updated);
        }
    }

    public Task<TResult> ExecuteAuthorizedAsync<TResult>(
        long userId,
        string accessToken,
        string sessionId,
        string deviceUuid,
        Func<PlayerRecord, TResult> onAuthorized,
        Func<TResult> onUnauthorized,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(onAuthorized);
        ArgumentNullException.ThrowIfNull(onUnauthorized);

        lock (sessionSync)
        {
            if (!playersById.TryGetValue(userId, out var player) ||
                string.IsNullOrWhiteSpace(accessToken) ||
                string.IsNullOrWhiteSpace(sessionId) ||
                !string.Equals(player.AccessToken, accessToken, StringComparison.Ordinal) ||
                !string.Equals(player.SessionId, sessionId, StringComparison.Ordinal) ||
                !string.Equals(player.DeviceUuid, deviceUuid, StringComparison.Ordinal))
            {
                return Task.FromResult(onUnauthorized());
            }

            return Task.FromResult(onAuthorized(player));
        }
    }

    Task<TResult> IInMemoryPlayerMutationSessionGate.ExecuteAuthorizedPlayerMutationAsync<TResult>(
        long userId,
        string accessToken,
        string sessionId,
        string deviceUuid,
        Func<PlayerRecord, InMemoryAuthorizedPlayerMutation<TResult>> onAuthorized,
        Func<TResult> onUnauthorized,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(onAuthorized);
        ArgumentNullException.ThrowIfNull(onUnauthorized);

        lock (sessionSync)
        {
            if (!playersById.TryGetValue(userId, out var player) ||
                string.IsNullOrWhiteSpace(accessToken) ||
                string.IsNullOrWhiteSpace(sessionId) ||
                !string.Equals(player.AccessToken, accessToken, StringComparison.Ordinal) ||
                !string.Equals(player.SessionId, sessionId, StringComparison.Ordinal) ||
                !string.Equals(player.DeviceUuid, deviceUuid, StringComparison.Ordinal))
            {
                return Task.FromResult(onUnauthorized());
            }

            var mutation = onAuthorized(player) ??
                throw new InvalidOperationException(
                    "An authorized player mutation must return a player snapshot.");
            if (mutation.UpdatedPlayer.UserId != player.UserId ||
                !string.Equals(
                    mutation.UpdatedPlayer.DeviceUuid,
                    player.DeviceUuid,
                    StringComparison.Ordinal) ||
                !string.Equals(
                    mutation.UpdatedPlayer.AccessToken,
                    player.AccessToken,
                    StringComparison.Ordinal) ||
                !string.Equals(
                    mutation.UpdatedPlayer.SessionId,
                    player.SessionId,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "An authorized player mutation cannot change the player session identity.");
            }

            playersById[userId] = mutation.UpdatedPlayer;
            return Task.FromResult(mutation.Result);
        }
    }

    public Task<PlayerRecord?> AdvanceIntroductionCheckpointAsync(
        long userId,
        string accessToken,
        int checkpoint,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrEmpty(accessToken))
        {
            return Task.FromResult<PlayerRecord?>(null);
        }

        while (true)
        {
            if (!playersById.TryGetValue(userId, out var current) ||
                !string.Equals(current.AccessToken, accessToken, StringComparison.Ordinal))
            {
                return Task.FromResult<PlayerRecord?>(null);
            }

            if (checkpoint <= current.IntroductionCheckpoint)
            {
                return Task.FromResult<PlayerRecord?>(current);
            }

            var updated = current with { IntroductionCheckpoint = checkpoint };
            if (playersById.TryUpdate(userId, updated, current))
            {
                return Task.FromResult<PlayerRecord?>(updated);
            }
        }
    }

    public Task<PlayerRecord?> SetUserNameAsync(
        long userId,
        string accessToken,
        string sessionId,
        string userName,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrEmpty(accessToken))
        {
            return Task.FromResult<PlayerRecord?>(null);
        }

        lock (sessionSync)
        {
            if (!playersById.TryGetValue(userId, out var current) ||
                !string.Equals(current.AccessToken, accessToken, StringComparison.Ordinal) ||
                (!string.IsNullOrEmpty(sessionId) &&
                 !string.Equals(current.SessionId, sessionId, StringComparison.Ordinal)))
            {
                return Task.FromResult<PlayerRecord?>(null);
            }

            var updated = current with { UserName = userName };
            playersById[userId] = updated;
            return Task.FromResult<PlayerRecord?>(updated);
        }
    }

    public Task<PlayerRecord?> SetUserCommentAsync(
        long userId,
        string accessToken,
        string sessionId,
        string userComment,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(userComment);

        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(sessionId))
        {
            return Task.FromResult<PlayerRecord?>(null);
        }

        lock (sessionSync)
        {
            if (!playersById.TryGetValue(userId, out var current) ||
                !string.Equals(current.AccessToken, accessToken, StringComparison.Ordinal) ||
                !string.Equals(current.SessionId, sessionId, StringComparison.Ordinal))
            {
                return Task.FromResult<PlayerRecord?>(null);
            }

            var updated = current with { UserComment = userComment };
            playersById[userId] = updated;
            return Task.FromResult<PlayerRecord?>(updated);
        }
    }

    public async Task<PlayerRecord?> SetProfileSettingAsync(
        long userId,
        string accessToken,
        string sessionId,
        PlayerProfileSettingRecord profileSetting,
        CancellationToken cancellationToken,
        int clientVersion = 0)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(profileSetting);

        if (!ProfileLayerPolicy.CanSave(profileSetting, clientVersion) ||
            string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(sessionId) ||
            !playersById.TryGetValue(userId, out var authorized) ||
            !string.Equals(authorized.AccessToken, accessToken, StringComparison.Ordinal) ||
            !string.Equals(authorized.SessionId, sessionId, StringComparison.Ordinal))
        {
            return null;
        }

        // The asset reader is deferred to avoid the existing player-session /
        // in-memory asset-store construction cycle. No entitlement is persisted.
        var ownedItemIds = await ReadProfileCharacterItemsAsync(userId, cancellationToken);
        if (!ProfileCharacterItemCatalog.HasEntitledSelections(
                profileSetting, ownedItemIds))
        {
            return null;
        }

        lock (sessionSync)
        {
            if (!playersById.TryGetValue(userId, out var current) ||
                (clientVersion < ProfileLayerPolicy.TenLayerClientVersion &&
                    current.ProfileSetting?.Characters.Count > 3) ||
                (clientVersion < MusicPackCatalog.MinimumClientVersion &&
                    (MusicPackCatalog.Contains(profileSetting.BgmId) || MusicPackCatalog.Contains(current.ProfileSetting?.BgmId ?? 0))) ||
                !string.Equals(current.AccessToken, accessToken, StringComparison.Ordinal) ||
                !string.Equals(current.SessionId, sessionId, StringComparison.Ordinal) ||
                !HomeCustomizationOptions.HasEntitledMediaSelections(
                    profileSetting.BackgroundId,
                    profileSetting.BgmId,
                    current.HomeBackgroundEntitlementItemIds,
                    current.HomeBgmEntitlementItemIds))
            {
                return null;
            }

            var updated = current with
            {
                ProfileSetting = profileSetting.Snapshot(),
                ProfileCharacterItemEntitlementItemIds = ownedItemIds
            };
            playersById[userId] = updated;
            return updated;
        }
    }

    private async Task<PlayerRecord?> AttachProfileCharacterItemsAsync(
        PlayerRecord? player,
        CancellationToken cancellationToken)
    {
        if (player is null)
        {
            return null;
        }

        return player with
        {
            ProfileCharacterItemEntitlementItemIds =
                await ReadProfileCharacterItemsAsync(player.UserId, cancellationToken)
        };
    }

    private async Task<IReadOnlyList<int>> ReadProfileCharacterItemsAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        var assets = profileItemAssetsReader is null
            ? PlayerAssetBalances.Empty
            : await profileItemAssetsReader(userId, cancellationToken);
        return assets.Items
            .Where(item => item.Amount > 0 && item.ItemId <= int.MaxValue &&
                item.ItemId >= int.MinValue &&
                ProfileCharacterItemCatalog.TryGetCharacterVariationId((int)item.ItemId, out _))
            .Select(item => (int)item.ItemId).Distinct().Order().ToArray();
    }

    public Task<TutorialGachaCompletion> CompleteTutorialGachaAsync(
        long userId,
        string accessToken,
        string sessionId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(sessionId))
        {
            return Task.FromResult(TutorialGachaCompletion.Unauthorized());
        }

        while (true)
        {
            if (!playersById.TryGetValue(userId, out var current))
            {
                return Task.FromResult(TutorialGachaCompletion.Unauthorized());
            }

            if (!string.Equals(current.AccessToken, accessToken, StringComparison.Ordinal) ||
                !string.Equals(current.SessionId, sessionId, StringComparison.Ordinal))
            {
                return Task.FromResult(TutorialGachaCompletion.Unauthorized());
            }

            if (current.TutorialGachaPlayed &&
                current.IntroductionCheckpoint >= TutorialProgress.CompatibilityPostGachaCheckpoint)
            {
                return Task.FromResult(new TutorialGachaCompletion(current, false, true));
            }

            var isFirstCompletion =
                !current.TutorialGachaPlayed &&
                current.IntroductionCheckpoint < TutorialProgress.CompatibilityPostGachaCheckpoint;
            var updated = current with
            {
                // Completing the one-shot draw must close the client's
                // tutorial gate in the same atomic state transition.
                IntroductionCheckpoint = Math.Max(
                    current.IntroductionCheckpoint,
                    TutorialProgress.CompatibilityPostGachaCheckpoint),
                TutorialGachaPlayed = true
            };
            if (playersById.TryUpdate(userId, updated, current))
            {
                return Task.FromResult(
                    new TutorialGachaCompletion(updated, isFirstCompletion, true));
            }
        }
    }

    public Task<PlayerRecord?> ReplaceCheckedFunctionIdsAsync(
        long userId,
        string accessToken,
        string sessionId,
        IReadOnlyCollection<int> functionIds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(sessionId))
        {
            return Task.FromResult<PlayerRecord?>(null);
        }

        var normalizedIds = functionIds.Distinct().Order().ToArray();
        while (true)
        {
            if (!playersById.TryGetValue(userId, out var current) ||
                !string.Equals(current.AccessToken, accessToken, StringComparison.Ordinal) ||
                !string.Equals(current.SessionId, sessionId, StringComparison.Ordinal))
            {
                return Task.FromResult<PlayerRecord?>(null);
            }

            var updated = current with { CheckedFunctionIds = normalizedIds };
            if (playersById.TryUpdate(userId, updated, current))
            {
                return Task.FromResult<PlayerRecord?>(updated);
            }
        }
    }

    public Task<PlayerRecord?> SetFavoriteUnitAsync(
        long userId,
        string accessToken,
        string sessionId,
        int unitId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(sessionId))
        {
            return Task.FromResult<PlayerRecord?>(null);
        }

        while (true)
        {
            if (!playersById.TryGetValue(userId, out var current) ||
                !string.Equals(current.AccessToken, accessToken, StringComparison.Ordinal) ||
                !string.Equals(current.SessionId, sessionId, StringComparison.Ordinal))
            {
                return Task.FromResult<PlayerRecord?>(null);
            }

            var updated = current with
            {
                FavoriteUnitId = unitId,
                IsFavoriteUnitPromotion = false
            };
            if (playersById.TryUpdate(userId, updated, current))
            {
                return Task.FromResult<PlayerRecord?>(updated);
            }
        }
    }

    public Task<PlayerRecord?> SetUnitViewPromotionAsync(
        long userId,
        string accessToken,
        string sessionId,
        int unitId,
        bool isViewPromotion,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(sessionId))
        {
            return Task.FromResult<PlayerRecord?>(null);
        }

        while (true)
        {
            if (!playersById.TryGetValue(userId, out var current) ||
                !string.Equals(current.AccessToken, accessToken, StringComparison.Ordinal) ||
                !string.Equals(current.SessionId, sessionId, StringComparison.Ordinal))
            {
                return Task.FromResult<PlayerRecord?>(null);
            }

            var unit = current.Units.FirstOrDefault(entry => entry.UnitId == unitId);
            if (unit is null)
            {
                return Task.FromResult<PlayerRecord?>(null);
            }

            var updatedUnit = unit with { IsViewPromotion = isViewPromotion };
            var updated = current with
            {
                Units = current.Units
                    .Select(entry => entry.UnitId == unitId ? updatedUnit : entry)
                    .ToArray()
            };
            if (playersById.TryUpdate(userId, updated, current))
            {
                return Task.FromResult<PlayerRecord?>(updated);
            }
        }
    }

    public Task<PlayerRecord?> SetHomeBgmAsync(
        long userId,
        string accessToken,
        string sessionId,
        int itemId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!HomeCustomizationOptions.IsVerifiedBgmItemId(itemId) ||
            string.IsNullOrEmpty(accessToken) ||
            string.IsNullOrEmpty(sessionId))
        {
            return Task.FromResult<PlayerRecord?>(null);
        }

        while (true)
        {
            if (!playersById.TryGetValue(userId, out var current) ||
                !string.Equals(current.AccessToken, accessToken, StringComparison.Ordinal) ||
                !string.Equals(current.SessionId, sessionId, StringComparison.Ordinal) ||
                !HomeCustomizationOptions.HasBgmSelection(itemId, current.HomeBgmEntitlementItemIds))
            {
                return Task.FromResult<PlayerRecord?>(null);
            }

            var updated = current with { HomeBgmId = itemId };
            if (playersById.TryUpdate(userId, updated, current))
            {
                return Task.FromResult<PlayerRecord?>(updated);
            }
        }
    }

    public Task<PlayerRecord?> SetHomeBackgroundAsync(
        long userId,
        string accessToken,
        string sessionId,
        int itemId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!HomeCustomizationOptions.IsVerifiedBackgroundItemId(itemId) ||
            string.IsNullOrEmpty(accessToken) ||
            string.IsNullOrEmpty(sessionId))
        {
            return Task.FromResult<PlayerRecord?>(null);
        }

        while (true)
        {
            if (!playersById.TryGetValue(userId, out var current) ||
                !string.Equals(current.AccessToken, accessToken, StringComparison.Ordinal) ||
                !string.Equals(current.SessionId, sessionId, StringComparison.Ordinal) ||
                !current.HomeBackgroundEntitlementItemIds.Contains(itemId))
            {
                return Task.FromResult<PlayerRecord?>(null);
            }

            var updated = current with { HomeBackgroundId = itemId };
            if (playersById.TryUpdate(userId, updated, current))
            {
                return Task.FromResult<PlayerRecord?>(updated);
            }
        }
    }

    public Task<PlayerRecord?> ReplaceNormalDecksAsync(
        long userId,
        string accessToken,
        string sessionId,
        IReadOnlyList<PlayerDeckRecord> decks,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(sessionId))
        {
            return Task.FromResult<PlayerRecord?>(null);
        }

        var normalizedDecks = NormalizeDecks(decks);
        while (true)
        {
            if (!playersById.TryGetValue(userId, out var current) ||
                !string.Equals(current.AccessToken, accessToken, StringComparison.Ordinal) ||
                !string.Equals(current.SessionId, sessionId, StringComparison.Ordinal))
            {
                return Task.FromResult<PlayerRecord?>(null);
            }

            var decksById = current.Decks.ToDictionary(deck => deck.DeckId);
            foreach (var deck in normalizedDecks)
            {
                decksById[deck.DeckId] = deck;
            }

            var updated = current with
            {
                Decks = decksById.Values.OrderBy(deck => deck.DeckId).ToArray()
            };
            if (playersById.TryUpdate(userId, updated, current))
            {
                return Task.FromResult<PlayerRecord?>(updated);
            }
        }
    }

    private PlayerRecord NewPlayer(long userId, string deviceUuid)
    {
        var createdAt = DateTimeOffset.UtcNow;
        return new PlayerRecord(
            userId,
            deviceUuid,
            $"L{userId}",
            "Local Player",
            CredentialGenerator.CryptoKey(),
            CredentialGenerator.AccessToken(),
            string.Empty,
            false,
            0,
            null,
            initialIntroductionCheckpoint,
            false,
            Array.Empty<int>())
        {
            Units = CompatibilityPlayerDefaults.CreateStarterUnits(createdAt),
            Decks = CompatibilityPlayerDefaults.CreateStarterDecks(),
            FavoriteUnitId = CompatibilityPlayerDefaults.FavoriteUnitId,
            IsFavoriteUnitPromotion = false,
            HomeBackgroundId = HomeCustomizationOptions.ResolveClientBackgroundSelectionItemId(
                CompatibilityPlayerDefaults.HomeBackgroundId,
                initialHomeBackgroundEntitlementItemIds),
            HomeBgmId = HomeCustomizationOptions.ResolveClientBgmSelectionItemId(
                CompatibilityPlayerDefaults.HomeBgmId,
                initialHomeBgmEntitlementItemIds),
            HomeBackgroundEntitlementItemIds = initialHomeBackgroundEntitlementItemIds,
            HomeBgmEntitlementItemIds = initialHomeBgmEntitlementItemIds
        };
    }

    private PlayerRecord RepairHomeCustomization(PlayerRecord player)
    {
        var backgroundItemIds = HomeCustomizationOptions.FilterVerifiedBackgroundItemIds(
            player.HomeBackgroundEntitlementItemIds
                .Concat(initialHomeBackgroundEntitlementItemIds));
        var bgmItemIds = HomeCustomizationOptions.FilterVerifiedBgmItemIds(
            player.HomeBgmEntitlementItemIds
                .Concat(initialHomeBgmEntitlementItemIds));

        return player with
        {
            HomeBackgroundEntitlementItemIds = backgroundItemIds,
            HomeBgmEntitlementItemIds = bgmItemIds,
            HomeBackgroundId = HomeCustomizationOptions.ResolveClientBackgroundSelectionItemId(
                player.HomeBackgroundId,
                backgroundItemIds),
            HomeBgmId = HomeCustomizationOptions.ResolveClientBgmSelectionItemId(
                player.HomeBgmId,
                bgmItemIds)
        };
    }

    private static IReadOnlyList<PlayerDeckRecord> NormalizeDecks(
        IReadOnlyList<PlayerDeckRecord> decks)
    {
        var normalized = decks
            .OrderBy(deck => deck.DeckId)
            .Select(
                deck => new PlayerDeckRecord(
                    deck.DeckId,
                    deck.Positions
                        .Where(position => position.UnitId > 0)
                        .OrderBy(position => position.Pos)
                        .Select(
                            position => position with
                            {
                                Equipments = position.Equipments
                                    .Where(equipment => equipment.AuthId > 0)
                                    .OrderBy(equipment => equipment.Slot)
                                    .ToArray()
                            })
                        .ToArray())
                {
                    AutoSettings = deck.AutoSettings
                })
            .ToList();

        return normalized;
    }
    internal string ReceivePresentboxUnits(long userId,
        IReadOnlyList<LostFlag.Server.Application.AlphaPlayableUnit> definitions, DateTimeOffset now,
        InMemoryBattleSettlementStore battle, Func<PlayerRecord, IReadOnlyList<PlayerUnitSkillRecord>, IReadOnlySet<int>, string> commit)
    {
        lock (sessionSync)
        {
            if (!playersById.TryGetValue(userId, out var player))
                throw new InvalidOperationException("Character gift recipient is missing.");
            var owned = player.Units.ToDictionary(unit => unit.UnitId);
            var initiallyOwned = owned.Keys.ToHashSet();
            var added = new List<LostFlag.Server.Application.AlphaPlayableUnit>();
            foreach (var unit in definitions)
                if (owned.TryAdd(unit.UnitId, new PlayerUnitRecord(unit.UnitId, now, 1, 0, 0, unit.BasicRank,
                    CompatibilityPlayerDefaults.StarterSkillMaxStep, false, 0, 0))) added.Add(unit);
            var updated = player with { Units = owned.Values.OrderBy(unit => unit.UnitId).ToArray() };
            var receipt = battle.ReceivePresentboxUnitSkills(userId, added, () => commit(updated,
                battle.GetUnitSkillsAsync(userId, CancellationToken.None).GetAwaiter().GetResult(), initiallyOwned));
            playersById[userId] = updated;
            return receipt;
        }
    }

}
