using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class MercenarySupportSlotRejectionEndpointTests(LostFlagFactory factory) : IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SlotRejectionLogsOnlyNumericEvidenceAndReturnsNativeFailure(string prefix)
    {
        using var capture = new MercenarySlotDiagnosticLogCapture();
        using var configured = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging => logging.AddProvider(capture));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IMercenarySupportStore>(new RejectingStore(MercenarySupportStatus.EquipmentSlotLocked));
                services.AddSingleton<MercenarySupportFlowService>();
            });
        });
        using var client = configured.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var response = await SendAsync(protocol, prefix, session, Selection(), "private-operation-id");
        MercenarySlotDiagnosticLogCapture.AssertNativeFailure(protocol, session, response);
        var entry = Assert.Single(capture.Entries);
        MercenarySlotDiagnosticLogCapture.AssertEvidence(entry, session, 101, 1, 1, 2, 42);
        Assert.DoesNotContain("private-operation-id", entry.Message);

        var malformed = Selection();
        malformed["unexpected"] = "not-for-diagnostics";
        var rejected = await SendAsync(protocol, prefix, session, malformed);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("invalid_mercenary_body", rejected.Envelope["error"]!["code"]!.ToString());
        Assert.Single(capture.Entries);
        var unauthorized = await protocol.PostEncryptedAsync(prefix + "/mercenary/start", session.Key,
            Selection(), session.UserId, session.Token, "forged-session");
        Assert.Equal(HttpStatusCode.BadRequest, unauthorized.StatusCode);
        Assert.Equal("unauthorized", unauthorized.Envelope["error"]!["code"]!.ToString());
        Assert.Single(capture.Entries);
    }

    [Theory]
    [InlineData("/api", (int)MercenarySupportStatus.Completed, null)]
    [InlineData("/api0000", (int)MercenarySupportStatus.Completed, null)]
    [InlineData("/api", (int)MercenarySupportStatus.Unauthorized, "unauthorized")]
    [InlineData("/api0000", (int)MercenarySupportStatus.Unauthorized, "unauthorized")]
    [InlineData("/api", (int)MercenarySupportStatus.Conflict, "mercenary_operation_conflict")]
    [InlineData("/api0000", (int)MercenarySupportStatus.Conflict, "mercenary_operation_conflict")]
    [InlineData("/api", (int)MercenarySupportStatus.InvalidSelection, "invalid_mercenary_body")]
    [InlineData("/api0000", (int)MercenarySupportStatus.InvalidSelection, "invalid_mercenary_body")]
    [InlineData("/api", (int)MercenarySupportStatus.UnitNotOwned, "mercenary_unit_not_owned")]
    [InlineData("/api0000", (int)MercenarySupportStatus.UnitNotOwned, "mercenary_unit_not_owned")]
    [InlineData("/api", (int)MercenarySupportStatus.EquipmentNotOwned, "mercenary_equipment_not_owned")]
    [InlineData("/api0000", (int)MercenarySupportStatus.EquipmentNotOwned, "mercenary_equipment_not_owned")]
    [InlineData("/api", (int)MercenarySupportStatus.EquipmentInWarehouse, "mercenary_equipment_in_warehouse")]
    [InlineData("/api0000", (int)MercenarySupportStatus.EquipmentInWarehouse, "mercenary_equipment_in_warehouse")]
    public async Task OtherResultsKeepExistingProtocolPathAndDoNotLogSlotValues(string prefix, int status, string? code)
    {
        using var capture = new MercenarySlotDiagnosticLogCapture();
        using var configured = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging => logging.AddProvider(capture));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IMercenarySupportStore>(new RejectingStore((MercenarySupportStatus)status));
                services.AddSingleton<MercenarySupportFlowService>();
            });
        });
        using var client = configured.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var response = await SendAsync(protocol, prefix, session, Selection());
        Assert.Empty(capture.Entries);
        if (code is null)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Null(response.Envelope["error"]);
        }
        else
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(code, response.Envelope["error"]!["code"]!.ToString());
            Assert.Null(response.Envelope["error"]!["reason"]);
        }
    }

    private static JsonObject Selection() => PostgresMercenarySupportEndpointTests.Selection((3, 101, 0, 42));
    private static Task<ProtocolHttpResponse> SendAsync(ProtocolTestClient protocol, string prefix,
        SupportTestSession session, JsonObject body, string? operation = null) =>
        protocol.PostEncryptedAsync(prefix + "/mercenary/start", session.Key, body,
            session.UserId, session.Token, session.SessionId, operationId: operation);

    private sealed class RejectingStore(MercenarySupportStatus status) : IMercenarySupportStore
    {
        public Task<IReadOnlyList<MercenarySupportRecord>?> ReadAsync(FriendSession session, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<MercenarySupportResult> SaveAsync(MercenarySupportCommand command,
            Func<IReadOnlyList<MercenarySupportRecord>, string> responseFactory, CancellationToken cancellationToken)
        {
            var selection = Assert.Single(command.Selections);
            var gear = Assert.Single(selection.Equipments);
            return Task.FromResult(new MercenarySupportResult(status,
                status == MercenarySupportStatus.Completed ? responseFactory([]) : null,
                // Deliberately present for other statuses: the flow must restrict the event.
                new(command.Session.UserId, selection.MercenaryId, selection.UnitId, 1, 1, gear.Slot, gear.AuthId)));
        }
    }
}

internal sealed class MercenarySlotDiagnosticLogCapture : ILoggerProvider
{
    public ConcurrentQueue<Entry> Entries { get; } = new();
    public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, Entries);
    public void Dispose() { }

    public static void AssertNativeFailure(ProtocolTestClient protocol, SupportTestSession session, ProtocolHttpResponse response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var error = response.Envelope["error"]!.AsObject();
        Assert.Equal("4200", error["code"]!.ToString());
        Assert.Equal("mercenary_equipment_slot_locked", error["reason"]!.ToString());
        Assert.Equal("派兵未保存", error["cap"]!.ToString());
        Assert.Contains("调整镜子", error["mes"]!.ToString());
        Assert.Null(error["debug"]);
        var button = Assert.Single(error["btns"]!.AsArray())!;
        Assert.Equal("50", button["type"]!.ToString());
        Assert.Equal("", button["url"]!.ToString());
        var body = protocol.DecryptResponseBody(response, session.Key);
        Assert.Equal("mercenary_equipment_slot_locked", body["lostflag_error_reason"]!.ToString());
        Assert.Single(body);
    }

    public static void AssertEvidence(Entry entry, SupportTestSession session,
        int unit, int rank, int allowed, int slot, int auth)
    {
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal(new[] { "{OriginalFormat}", "AllowedCount", "EquipmentAuthId", "EquipmentSlot",
            "MercenaryId", "TraceId", "UnitId", "UnitRank", "UserId" }.Order(), entry.Fields.Keys.Order());
        Assert.Equal(session.Id, entry.Fields["UserId"]);
        Assert.Equal(3, entry.Fields["MercenaryId"]);
        Assert.Equal(unit, entry.Fields["UnitId"]);
        Assert.Equal(rank, entry.Fields["UnitRank"]);
        Assert.Equal(allowed, entry.Fields["AllowedCount"]);
        Assert.Equal(slot, entry.Fields["EquipmentSlot"]);
        Assert.Equal(auth, entry.Fields["EquipmentAuthId"]);
        Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<string>(entry.Fields["TraceId"])));
        Assert.Contains("mercenary_equipment_slot_locked", entry.Message);
        foreach (var secret in new[] { session.Token, session.SessionId, session.Key, session.Uuid })
            Assert.DoesNotContain(secret, entry.Message);
    }

    internal sealed record Entry(LogLevel Level, string Message, IReadOnlyDictionary<string, object?> Fields);
    private sealed class CaptureLogger(string category, ConcurrentQueue<Entry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (category != "Mercenary") return;
            var fields = Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(state).ToDictionary();
            entries.Enqueue(new(level, formatter(state, exception), fields));
        }
    }
}
