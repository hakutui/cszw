using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class GuestEntryTests
{
    [Fact]
    public async Task FirstVisitAndResumeUseTheSameSaveWithoutSharingOtherSessions()
    {
        var store = new InMemoryPlayerStore();
        var (first, issued) = await GuestEntry.ResolveAsync(store, new(), default);
        Assert.True(issued);
        Assert.True(Guid.TryParse(first.DeviceUuid, out _));
        var (other, _) = await GuestEntry.ResolveAsync(store, new(), default);
        Assert.NotEqual(first.UserId, other.UserId);
        var created = await store.MarkCreatedAsync(first.UserId, first.AccessToken, default);
        Assert.NotNull(created);
        var login = await store.LoginAsync(first.UserId, default);
        Assert.NotNull(await store.GetAuthorizedAsync(first.UserId, login.AccessToken, login.SessionId, true, default));
        Assert.Null(await store.GetAuthorizedAsync(first.UserId, other.AccessToken, login.SessionId, true, default));
        Assert.Null(await store.GetAuthorizedAsync(other.UserId, login.AccessToken, login.SessionId, true, default));
        var (again, renewed) = await GuestEntry.ResolveAsync(store, new() { ["uuid"] = first.DeviceUuid }, default);
        Assert.False(renewed);
        Assert.True(again.IsCreated);
        Assert.Equal(first.UserId, again.UserId);
        Assert.Equal(1, again.TotalLoginCount);
        var next = await store.LoginAsync(again.UserId, default);
        Assert.NotEqual(login.SessionId, next.SessionId);
        Assert.Null(await store.GetAuthorizedAsync(first.UserId, login.AccessToken, login.SessionId, true, default));
    }

    [Fact]
    public async Task ConcurrentGuestRequestsConvergeOnOnePlayer()
    {
        var store = new InMemoryPlayerStore();
        var id = Guid.NewGuid().ToString("D");
        var logins = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => GuestEntry.ResolveAsync(store, new() { ["uuid"] = id }, default))));
        Assert.Single(logins.Select(x => x.Player.UserId).Distinct());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-guest")]
    [InlineData("00000000000000000000000000000000")]
    public async Task MalformedCredentialDoesNotCreateAnotherSave(string invalid)
    {
        await Assert.ThrowsAsync<ProtocolException>(() => GuestEntry.ResolveAsync(
            new InMemoryPlayerStore(), new() { ["uuid"] = invalid }, default));
    }
}
