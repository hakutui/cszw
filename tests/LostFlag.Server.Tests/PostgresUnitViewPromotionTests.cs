using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresUnitViewPromotionTests
{
    [Fact]
    public async Task LocalPostgresPersistsUnitViewPromotionAcrossStoreInstances()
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
            $"unit-view-promotion-pg-{Guid.NewGuid():N}",
            CancellationToken.None);
        await store.MarkCreatedAsync(pending.UserId, pending.AccessToken, CancellationToken.None);
        var loggedIn = await store.LoginAsync(pending.UserId, CancellationToken.None);
        var favorite = await store.SetFavoriteUnitAsync(
            loggedIn.UserId,
            loggedIn.AccessToken,
            loggedIn.SessionId,
            101,
            CancellationToken.None);
        Assert.NotNull(favorite);
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "UPDATE players SET is_favorite_unit_promotion = TRUE WHERE user_id = @user_id;",
                connection);
            command.Parameters.AddWithValue("user_id", favorite!.UserId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        var updated = await store.SetUnitViewPromotionAsync(
            favorite!.UserId,
            favorite.AccessToken,
            favorite.SessionId,
            201,
            isViewPromotion: true,
            CancellationToken.None);

        Assert.NotNull(updated);
        Assert.True(updated!.Units.Single(unit => unit.UnitId == 201).IsViewPromotion);
        Assert.False(updated.Units.Single(unit => unit.UnitId == 101).IsViewPromotion);
        Assert.Equal(101, updated.FavoriteUnitId);
        Assert.True(updated.IsFavoriteUnitPromotion);

        var reset = await store.SetUnitViewPromotionAsync(
            favorite.UserId,
            favorite.AccessToken,
            favorite.SessionId,
            201,
            isViewPromotion: false,
            CancellationToken.None);
        Assert.NotNull(reset);
        Assert.False(reset!.Units.Single(unit => unit.UnitId == 201).IsViewPromotion);

        updated = await store.SetUnitViewPromotionAsync(
            favorite.UserId,
            favorite.AccessToken,
            favorite.SessionId,
            201,
            isViewPromotion: true,
            CancellationToken.None);
        Assert.NotNull(updated);

        var reloadedStore = new PostgresPlayerStore(configuration);
        await reloadedStore.InitializeAsync(CancellationToken.None);
        var reloaded = await reloadedStore.GetAuthorizedAsync(
            favorite.UserId,
            favorite.AccessToken,
            favorite.SessionId,
            requireSessionId: true,
            CancellationToken.None);

        Assert.NotNull(reloaded);
        Assert.True(reloaded!.Units.Single(unit => unit.UnitId == 201).IsViewPromotion);
        Assert.False(reloaded.Units.Single(unit => unit.UnitId == 101).IsViewPromotion);
        Assert.Equal(101, reloaded.FavoriteUnitId);
        Assert.True(reloaded.IsFavoriteUnitPromotion);
    }

    [Fact]
    public async Task LocalPostgresRejectsAnUnownedUnitOrStaleSession()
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
            $"unit-view-promotion-invalid-{Guid.NewGuid():N}",
            CancellationToken.None);
        await store.MarkCreatedAsync(pending.UserId, pending.AccessToken, CancellationToken.None);
        var loggedIn = await store.LoginAsync(pending.UserId, CancellationToken.None);

        var rotated = await store.LoginAsync(pending.UserId, CancellationToken.None);

        var unavailable = await store.SetUnitViewPromotionAsync(
            loggedIn.UserId,
            loggedIn.AccessToken,
            loggedIn.SessionId,
            999999,
            isViewPromotion: true,
            CancellationToken.None);
        Assert.Null(unavailable);

        var stale = await store.SetUnitViewPromotionAsync(
            loggedIn.UserId,
            loggedIn.AccessToken,
            $"{loggedIn.SessionId}-stale",
            201,
            isViewPromotion: true,
            CancellationToken.None);
        Assert.Null(stale);

        var expiredByLogin = await store.SetUnitViewPromotionAsync(
            loggedIn.UserId,
            loggedIn.AccessToken,
            loggedIn.SessionId,
            201,
            isViewPromotion: true,
            CancellationToken.None);
        Assert.Null(expiredByLogin);

        var current = await store.GetAuthorizedAsync(
            rotated.UserId,
            rotated.AccessToken,
            rotated.SessionId,
            requireSessionId: true,
            CancellationToken.None);
        Assert.NotNull(current);
        Assert.False(current!.Units.Single(unit => unit.UnitId == 201).IsViewPromotion);
    }
}
