using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresFavoriteUnitTests
{
    [Fact]
    public async Task LocalPostgresPersistsAnUnownedPublicAlphaFavoriteWithoutGrantingIt()
    {
        var connectionString = PostgresTestEnvironment.RequireConnectionString();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:LostFlag"] = connectionString
                })
            .Build();

        await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
        var store = new PostgresPlayerStore(configuration);
        await store.InitializeAsync(CancellationToken.None);
        var pending = await store.GetOrCreatePendingAsync(
            $"favorite-pg-{Guid.NewGuid():N}",
            CancellationToken.None);
        await store.MarkCreatedAsync(pending.UserId, pending.AccessToken, CancellationToken.None);
        var loggedIn = await store.LoginAsync(pending.UserId, CancellationToken.None);

        var updated = await store.SetFavoriteUnitAsync(
            loggedIn.UserId,
            loggedIn.AccessToken,
            loggedIn.SessionId,
            301,
            CancellationToken.None);

        Assert.NotNull(updated);
        Assert.Equal(301, updated!.FavoriteUnitId);
        Assert.False(updated.IsFavoriteUnitPromotion);
        Assert.DoesNotContain(updated.Units, unit => unit.UnitId == 301);

        var reloadedStore = new PostgresPlayerStore(configuration);
        await reloadedStore.InitializeAsync(CancellationToken.None);
        var reloaded = await reloadedStore.GetAuthorizedAsync(
            loggedIn.UserId,
            loggedIn.AccessToken,
            loggedIn.SessionId,
            requireSessionId: true,
            CancellationToken.None);

        Assert.NotNull(reloaded);
        Assert.Equal(301, reloaded!.FavoriteUnitId);
        Assert.DoesNotContain(reloaded.Units, unit => unit.UnitId == 301);
    }

    [Fact]
    public async Task LocalPostgresFavoriteMutationStillRequiresTheCurrentSession()
    {
        var connectionString = PostgresTestEnvironment.RequireConnectionString();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:LostFlag"] = connectionString
                })
            .Build();

        await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
        var store = new PostgresPlayerStore(configuration);
        await store.InitializeAsync(CancellationToken.None);
        var pending = await store.GetOrCreatePendingAsync(
            $"favorite-pg-invalid-{Guid.NewGuid():N}",
            CancellationToken.None);
        await store.MarkCreatedAsync(pending.UserId, pending.AccessToken, CancellationToken.None);
        var loggedIn = await store.LoginAsync(pending.UserId, CancellationToken.None);

        var updated = await store.SetFavoriteUnitAsync(
            loggedIn.UserId,
            loggedIn.AccessToken,
            $"{loggedIn.SessionId}-stale",
            301,
            CancellationToken.None);

        Assert.Null(updated);
    }
}
