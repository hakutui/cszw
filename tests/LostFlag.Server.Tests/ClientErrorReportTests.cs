using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Diagnostics;
using LostFlag.Server.Endpoints;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ClientErrorReportTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 7, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AuthenticatedReportsUseCurrentSessionAndPreserveOwnerAcrossRestart()
    {
        using var scope = new StoreScope();
        var players = new InMemoryPlayerStore();
        var first = await players.GetOrCreatePendingAsync("device-one", default);
        first = await players.LoginAsync(first.UserId, default);
        var second = await players.GetOrCreatePendingAsync("device-two", default);
        second = await players.LoginAsync(second.UserId, default);
        var flow = new AuthenticatedClientDiagnosticFlow(players, scope.Store, scope.Clock);
        var report = Report() with { Source = "unity", ErrorCode = "E199", ModuleRevision = "error-reports-v2" };
        var body = new JsonObject
        {
            ["report"] = JsonSerializer.SerializeToNode(report), ["kind"] = "error",
            ["exception"] = "System.NullReferenceException",
            ["frames"] = new JsonArray("SkillParamaterUtility.GetPassiveSkillLevel"),
            ["log"] = "code=E199 class=System.NullReferenceException"
        };
        ProtocolRequest Request(PlayerRecord player, JsonObject data, string? session = null, bool encrypted = true) =>
            new(new ProtocolHeader { AccessToken = player.AccessToken, SessionId = session ?? player.SessionId },
                data, encrypted, "", player);

        await Assert.ThrowsAsync<ProtocolException>(() => flow.ReceiveAsync(Request(first, body, "invalid"), default));
        await Assert.ThrowsAsync<ProtocolException>(() => flow.ReceiveAsync(Request(first, body, encrypted: false), default));
        Assert.Empty(scope.ReportFiles);
        await flow.ReceiveAsync(Request(first, body), default);
        var stored = JsonSerializer.Deserialize<StoredClientErrorReport>(File.ReadAllBytes(Assert.Single(scope.ReportFiles)))!;
        Assert.Equal(first.UserId, stored.Diagnostic!.UserId);
        Assert.Equal("SkillParamaterUtility.GetPassiveSkillLevel", Assert.Single(stored.Diagnostic.Frames));
        Assert.Equal("code=E199 class=System.NullReferenceException", stored.Diagnostic.Log);
        var restarted = scope.NewStore();
        Assert.Equal(ClientErrorReportWriteResult.Duplicate, restarted.TryWrite(report, stored.Diagnostic));
        Assert.Equal(ClientErrorReportWriteResult.Invalid, restarted.TryWrite(report, stored.Diagnostic with { UserId = second.UserId }));
        Assert.Equal(ClientErrorReportWriteResult.Invalid, restarted.TryWrite(report));

        var forgedBody = (JsonObject)body.DeepClone();
        forgedBody["user_id"] = second.UserId;
        forgedBody["uuid"] = second.DeviceUuid;
        await Assert.ThrowsAsync<ProtocolException>(() => flow.ReceiveAsync(Request(first, forgedBody), default));
        var privateBody = (JsonObject)body.DeepClone();
        privateBody["exception"] = "password=secret";
        await Assert.ThrowsAsync<ProtocolException>(() => flow.ReceiveAsync(Request(first, privateBody), default));
        Assert.DoesNotContain("secret", File.ReadAllText(Assert.Single(scope.ReportFiles)));
        Assert.False(ClientErrorReport.TryParse(Serialize(report), Now, out _));
    }

    [Fact]
    public void AuthenticatedDeviceReportsDoNotInventErrors()
    {
        using var scope = new StoreScope();
        var report = Report() with { Source = "device", ErrorCode = "none", ModuleRevision = "error-reports-v2" };
        var diagnostic = new AuthenticatedClientDiagnostic(123, "device", "", []);
        Assert.Equal(ClientErrorReportWriteResult.Invalid, scope.Store.TryWrite(report));
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(report, diagnostic));
        Assert.Equal(ClientErrorReportWriteResult.Duplicate, scope.NewStore().TryWrite(report, diagnostic));
        Assert.Equal(ClientErrorReportWriteResult.Invalid, scope.Store.TryWrite(report with { ReportId = Guid.NewGuid() },
            diagnostic with { Exception = "SomeException" }));
    }

    [Fact]
    public void AuthenticatedDiagnosticLogIsBoundedAndRedacted()
    {
        var valid = new AuthenticatedClientDiagnostic(123, "error", "unknown", [], new string('x', 32768));
        Assert.True(valid.IsValid());
        Assert.False((valid with { Log = new string('x', 32769) }).IsValid());
        Assert.False((valid with { Log = "authorization=secret" }).IsValid());
        Assert.True((valid with { Frames = Enumerable.Repeat("Frame", 16).ToArray() }).IsValid());
        Assert.True((valid with { Log = "中文日志\t异常\r\n😀" }).IsValid());
        foreach (var unsafeLog in new[] { "nul\0", "escape\u001b", "delete\u007f", "control\u0085", "\ud800", "\udc00" })
            Assert.False((valid with { Log = unsafeLog }).IsValid());
    }

    [Fact]
    public void MaximumCharacterLogWithEscapesAndUnicodePersistsAcrossRestart()
    {
        using var scope = new StoreScope();
        var report = Report();
        var log = "中文日志\"\\\r\n\t😀".PadRight(32768, 'x');
        var diagnostic = new AuthenticatedClientDiagnostic(123, "error", "unknown", [], log);
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(report, diagnostic));
        var raw = File.ReadAllBytes(Assert.Single(scope.ReportFiles));
        Assert.InRange(raw.Length, ClientErrorReport.MaximumBodyBytes + 1, ClientErrorReportStore.MaximumRecordBytes);
        Assert.Contains("中文日志", Encoding.UTF8.GetString(raw));
        var stored = JsonSerializer.Deserialize<StoredClientErrorReport>(raw)!;
        Assert.Equal(log, stored.Diagnostic!.Log);
        Assert.Equal(ClientErrorReportWriteResult.Duplicate, scope.NewStore().TryWrite(report, stored.Diagnostic));
        Assert.Equal(ClientErrorReportWriteResult.Invalid,
            scope.NewStore().TryWrite(report, stored.Diagnostic with { UserId = 456 }));
    }

    [Theory]
    [InlineData('"')]
    [InlineData('\\')]
    [InlineData('中')]
    public void SerializedRecordByteLimitRejectsExpansionBeforeEvicting(char character)
    {
        using var scope = new StoreScope();
        scope.Options.MaximumFiles = 1;
        var accepted = Report();
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(accepted));
        var diagnostic = new AuthenticatedClientDiagnostic(123, "error", "unknown", [], new string(character, 32768));
        Assert.True(diagnostic.IsValid());
        Assert.Equal(ClientErrorReportWriteResult.Invalid, scope.Store.TryWrite(Report(), diagnostic));
        Assert.Equal(ClientErrorReportWriteResult.Duplicate, scope.NewStore().TryWrite(accepted));
    }

    [Fact]
    public void NativeJsonFixtureMatchesReceiverContract()
    {
        // Exact output from ClientErrorReportsHost --fixture; no hand-authored DTO serialization.
        const string fixture = """
            {"schema_version":1,"report_id":"c1100000-1111-4111-8111-111111111111","installation_id":"a1100000-1111-4111-8111-111111111111","occurred_at_unix_ms":1804464000000,"client_version":"1.9.6","module_revision":"error-reports-v1","source":"ui","error_code":"E104","protocol_code":"none","text_length":0,"http408":false}
            """;
        var bytes = Encoding.UTF8.GetBytes(fixture);
        Assert.True(ClientErrorReport.TryParse(bytes, DateTimeOffset.FromUnixTimeMilliseconds(1804464000000), out var report));
        Assert.Equal("E104", report!.ErrorCode);
        Assert.Equal("none", report.ProtocolCode);
    }

    [Fact]
    public void ContractAcceptsOnlyExactFiniteSchema()
    {
        var body = Serialize(Report());
        Assert.True(ClientErrorReport.TryParse(body, Now, out var parsed));
        Assert.Equal(Report().ClientVersion, parsed!.ClientVersion);
        foreach (var field in new[] { "message", "stack", "url", "cookie", "auth", "raw_log" })
        {
            var json = JsonNode.Parse(body)!.AsObject();
            json[field] = "private";
            Assert.False(ClientErrorReport.TryParse(Encoding.UTF8.GetBytes(json.ToJsonString()), Now, out _));
        }
        var duplicate = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(body).Replace("{", "{\"schema_version\":1,"));
        Assert.False(ClientErrorReport.TryParse(duplicate, Now, out _));
        Assert.False(ClientErrorReport.TryParse(Encoding.UTF8.GetBytes("{}"), Now, out _));
        Assert.False(ClientErrorReport.TryParse(new byte[4097], Now, out _));
    }

    [Theory]
    [InlineData("schema_version", "2")]
    [InlineData("schema_version", "\"1\"")]
    [InlineData("report_id", "\"00000000-0000-0000-0000-000000000000\"")]
    [InlineData("installation_id", "\"bad\"")]
    [InlineData("client_version", "\"1.9.8\"")]
    [InlineData("module_revision", "\"v2\"")]
    [InlineData("source", "\"crash\"")]
    [InlineData("error_code", "\"E108\"")]
    [InlineData("protocol_code", "\"123456789\"")]
    [InlineData("protocol_code", "\"-1\"")]
    [InlineData("protocol_code", "123")]
    [InlineData("text_length", "-1")]
    [InlineData("text_length", "1048577")]
    [InlineData("http408", "1")]
    [InlineData("http408", "null")]
    public void ContractRejectsWrongTypesAndValues(string field, string value)
    {
        var json = JsonNode.Parse(Serialize(Report()))!.AsObject();
        json[field] = JsonNode.Parse(value);
        Assert.False(ClientErrorReport.TryParse(Encoding.UTF8.GetBytes(json.ToJsonString()), Now, out _));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("business")]
    [InlineData("0")]
    [InlineData("12345678")]
    public void ContractAllowsProtocolVocabulary(string code) =>
        Assert.True(ClientErrorReport.TryParse(Serialize(Report() with { ProtocolCode = code }), Now, out _));

    [Theory]
    [InlineData("1.9.6", "v1|sdk=30|os=11|manufacturer=Example|model=Demo01|abi=test|environment=unknown|evidence=demo")]
    [InlineData("1.9.7", "v1|sdk=30|os=11|manufacturer=Example|model=Demo01|abi=test|environment=physical_likely|evidence=demo")]
    public void DeviceHintIsBoundedAndOptionalAcrossSupportedVersions(string version, string device)
    {
        var report = Report() with { ClientVersion = version, ClientDevice = device };
        Assert.True(ClientErrorReport.TryParse(Serialize(report), Now, out var parsed));
        Assert.Equal(device, parsed!.ClientDevice);
        Assert.Equal(version, parsed.ClientVersion);
        var old = JsonNode.Parse(Serialize(report))!.AsObject();
        old.Remove("client_device");
        Assert.True(ClientErrorReport.TryParse(Encoding.UTF8.GetBytes(old.ToJsonString()), Now, out parsed));
        Assert.Equal("unknown", parsed!.ClientDevice);
        Assert.True(ClientErrorReport.TryParse(Serialize(report with { ClientDevice = "private\nraw\"" }), Now, out parsed));
        Assert.Equal("unknown", parsed!.ClientDevice);
        Assert.False(ClientErrorReport.TryParse(Serialize(report with { ClientDevice = new string('a', 513) }), Now, out _));
        using var scope = new StoreScope();
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(report));
        var saved = JsonSerializer.Deserialize<StoredClientErrorReport>(File.ReadAllBytes(Assert.Single(scope.ReportFiles)))!;
        Assert.Equal(device, saved.Report.ClientDevice);
        var invalid = report with { ReportId = Guid.NewGuid(), ClientDevice = "private\nraw\"" };
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(invalid));
        Assert.DoesNotContain(scope.ReportFiles, file => File.ReadAllText(file).Contains("private"));
    }

    [Fact]
    public async Task RealProgramAcceptsAnonymousReportWithProductionProtectionEnabled()
    {
        using var scope = new StoreScope();
        using var factory = new ServerProtectionTests.ProtectionFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ClientErrorReports:Enabled", "true");
            builder.UseSetting("ClientErrorReports:StorageDirectory", scope.Directory);
            builder.UseSetting("ServerProtection:RequireEncryptedApiTransport", "true");
            using var key = System.Security.Cryptography.RSA.Create(3072);
            builder.UseSetting("ServerProtection:TransportPrivateKeyPkcs8Base64",
                Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
        });
        using var client = factory.CreateClient();
        var report = Report() with { OccurredAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ClientVersion = "1.9.7" };
        using var content = new StringContent(JsonSerializer.Serialize(report), Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/diagnostics/v1/client-errors", content)).StatusCode);
        Assert.Single(scope.ReportFiles);
    }

    [Fact]
    public void TimeBoundaryIsEventTimeAndStrictlyRecent72Hours()
    {
        Assert.False(ParseAt(Now.AddHours(-72)));
        Assert.True(ParseAt(Now.AddHours(-72).AddMilliseconds(1)));
        Assert.True(ParseAt(Now.AddMinutes(5)));
        Assert.False(ParseAt(Now.AddMinutes(5).AddMilliseconds(1)));
        Assert.False(ParseAt(DateTimeOffset.MinValue));
        bool ParseAt(DateTimeOffset occurred) => ClientErrorReport.TryParse(
            Serialize(Report() with { OccurredAtUnixMs = occurred.ToUnixTimeMilliseconds() }), Now, out _);
    }

    [Fact]
    public void StoreDeduplicatesAcrossRestartAndExpiresOnEventBoundary()
    {
        using var scope = new StoreScope();
        var report = Report() with { OccurredAtUnixMs = Now.AddHours(-72).AddMilliseconds(1).ToUnixTimeMilliseconds() };
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(report));
        Assert.Equal(ClientErrorReportWriteResult.Duplicate, scope.Store.TryWrite(report with { ErrorCode = "E199" }));
        var restarted = scope.NewStore();
        Assert.True(restarted.Cleanup());
        Assert.Equal(ClientErrorReportWriteResult.Duplicate, restarted.TryWrite(report));
        var stored = JsonSerializer.Deserialize<StoredClientErrorReport>(File.ReadAllBytes(Assert.Single(scope.ReportFiles)))!;
        Assert.Equal(Now.ToUnixTimeMilliseconds(), stored.ReceivedAtUnixMs);
        scope.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(restarted.Cleanup());
        Assert.Empty(scope.ReportFiles);
        Assert.Equal(ClientErrorReportWriteResult.Invalid, restarted.TryWrite(report));
    }

    [Fact]
    public void StartupRemovesExpiredOwnedReportsAndPreservesUnrelatedFiles()
    {
        using var scope = new StoreScope();
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(Report()));
        var unrelated = Path.Combine(scope.Directory, "keep.txt");
        File.WriteAllText(unrelated, "keep");
        var misleading = Path.Combine(scope.Directory, $"lfce1-{Now.ToUnixTimeMilliseconds():D13}-{Guid.NewGuid():N}-{Guid.NewGuid():N}.json");
        File.WriteAllText(misleading, "unrelated");
        scope.Clock.Advance(TimeSpan.FromHours(72));
        Assert.True(scope.NewStore().Cleanup());
        Assert.True(File.Exists(unrelated));
        Assert.True(File.Exists(misleading));
        Assert.Equal(2, scope.ReportFiles.Length);
    }

    [Fact]
    public void StoreCapacityRotatesWhileFreeSpaceFailurePreservesReports()
    {
        using var scope = new StoreScope();
        scope.FreeBytes = scope.Options.MinimumFreeBytes;
        Assert.Equal(ClientErrorReportWriteResult.Unavailable, scope.Store.TryWrite(Report()));
        Assert.Empty(scope.ReportFiles);
        scope.FreeBytes = long.MaxValue;
        scope.Options.MaximumStorageBytes = ClientErrorReportStore.PerFileReserveBytes + 4096;
        var results = Enumerable.Range(0, 32).Select(_ => scope.Store.TryWrite(Report())).ToArray();
        Assert.All(results, result => Assert.Equal(ClientErrorReportWriteResult.Stored, result));
        Assert.Single(scope.ReportFiles);
        Assert.InRange(scope.ReportFiles.Sum(path => new FileInfo(path).Length), 1L, 4096L);
        var before = scope.ReportFiles.Length;
        scope.FreeBytes = 0;
        Assert.Equal(ClientErrorReportWriteResult.Unavailable, scope.Store.TryWrite(Report()));
        Assert.Equal(before, scope.ReportFiles.Length);
    }

    [Fact]
    public void DiskBelowTwentyGiBCanStoreWithinBudget()
    {
        using var scope = new StoreScope();
        scope.FreeBytes = 3L * 1024 * 1024 * 1024;
        Assert.True(scope.Options.IsValid());
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(Report()));
        Assert.Single(scope.ReportFiles);
    }

    [Fact]
    public void FreeSpaceReservesMetadataAndBodyBeforeCreatingAReport()
    {
        using var scope = new StoreScope();
        scope.FreeBytes = scope.Options.MinimumFreeBytes +
            ClientErrorReportStore.PerFileReserveBytes + ClientErrorReport.MaximumBodyBytes;
        Assert.True(scope.Store.Cleanup());
        var report = Report();
        var charge = ClientErrorReportStore.PerFileReserveBytes +
            JsonSerializer.SerializeToUtf8Bytes(new StoredClientErrorReport(Now.ToUnixTimeMilliseconds(), report)).LongLength;
        scope.FreeBytes = scope.Options.MinimumFreeBytes + charge - 1;
        Assert.Equal(ClientErrorReportWriteResult.Unavailable, scope.Store.TryWrite(report));
        Assert.Empty(scope.ReportFiles);
        scope.FreeBytes++;
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(report));
        Assert.Single(scope.ReportFiles);
    }

    [Fact]
    public void FileCountRotatesWhileInvalidStorageLocationsFailClosed()
    {
        using var scope = new StoreScope();
        scope.Options.MaximumFiles = 1;
        var first = Report();
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(first));
        var latest = Report();
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(latest));
        Assert.Equal(latest.ReportId, JsonSerializer.Deserialize<StoredClientErrorReport>(
            File.ReadAllBytes(Assert.Single(scope.ReportFiles)))!.Report.ReportId);
        var unsafeStore = new ClientErrorReportStore(scope.Options, scope.Directory, scope.Clock, _ => long.MaxValue);
        Assert.False(unsafeStore.IsEnabled);
        scope.Options.StorageDirectory = Path.GetPathRoot(scope.Directory)!;
        Assert.False(scope.NewStore().IsEnabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CapacityEvictsOldestEventRegardlessOfArrivalOrderAndAfterRestart(bool byteCap)
    {
        using var scope = new StoreScope();
        var recent = Report() with { OccurredAtUnixMs = Now.AddHours(-1).ToUnixTimeMilliseconds() };
        var oldest = Report() with { OccurredAtUnixMs = Now.AddHours(-3).ToUnixTimeMilliseconds() };
        if (byteCap) scope.Options.MaximumStorageBytes = 2 * Charge(recent);
        else scope.Options.MaximumFiles = 2;
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(recent));
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(oldest));
        var incoming = Report();
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.NewStore().TryWrite(incoming));
        Assert.Equal(new[] { recent.ReportId, incoming.ReportId }.Order(), StoredIds(scope).Order());
        var next = Report() with { OccurredAtUnixMs = Now.AddMinutes(1).ToUnixTimeMilliseconds() };
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.NewStore().TryWrite(next));
        Assert.Equal(new[] { incoming.ReportId, next.ReportId }.Order(), StoredIds(scope).Order());
        Assert.True(scope.ReportFiles.Sum(path => new FileInfo(path).Length + ClientErrorReportStore.PerFileReserveBytes)
            <= scope.Options.MaximumStorageBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StartupCleanupReconcilesLoweredCapByKeepingNewestReports(bool byteCap)
    {
        using var scope = new StoreScope();
        var reports = Enumerable.Range(0, 3).Select(index => Report() with
            { OccurredAtUnixMs = Now.AddHours(index - 3).ToUnixTimeMilliseconds() }).ToArray();
        foreach (var report in reports.Reverse())
            Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(report));
        if (byteCap) scope.Options.MaximumStorageBytes = Charge(reports[2]) + 4096;
        else scope.Options.MaximumFiles = 1;
        Assert.True(scope.NewStore().Cleanup());
        Assert.Equal(new[] { reports[2].ReportId }, StoredIds(scope));
    }

    [Fact]
    public void InvalidDuplicateAndPhysicalDiskFailureDoNotEvictAfterLoweredCapRestart()
    {
        using var scope = new StoreScope();
        var first = Report() with { OccurredAtUnixMs = Now.AddHours(-1).ToUnixTimeMilliseconds() };
        var latest = Report();
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(first));
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(latest));
        scope.Options.MaximumFiles = 1;
        Assert.Equal(ClientErrorReportWriteResult.Invalid, scope.NewStore().TryWrite(Report() with { ErrorCode = "private" }));
        Assert.Equal(ClientErrorReportWriteResult.Duplicate, scope.NewStore().TryWrite(latest));
        scope.FreeBytes = 0;
        Assert.Equal(ClientErrorReportWriteResult.Duplicate, scope.NewStore().TryWrite(latest));
        Assert.Equal(ClientErrorReportWriteResult.Unavailable, scope.NewStore().TryWrite(Report()));
        var failing = new ClientErrorReportStore(scope.Options, Path.Combine(scope.Root, "wwwroot"), scope.Clock,
            _ => throw new IOException("synthetic disk probe fault"));
        Assert.Equal(ClientErrorReportWriteResult.Unavailable, failing.TryWrite(Report()));
        Assert.Equal(new[] { first.ReportId, latest.ReportId }.Order(), StoredIds(scope).Order());
    }

    [Fact]
    public void UnownedFilesCannotCauseFutileEvictionOfAcceptedReports()
    {
        using var scope = new StoreScope();
        var accepted = Report();
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(accepted));
        var unrelated = Path.Combine(scope.Directory, "keep.txt");
        File.WriteAllText(unrelated, "keep");
        scope.Options.MaximumStorageBytes = ClientErrorReportStore.PerFileReserveBytes + 4096;
        Assert.Equal(ClientErrorReportWriteResult.Unavailable, scope.NewStore().TryWrite(Report()));
        Assert.Equal("keep", File.ReadAllText(unrelated));
        Assert.Equal(new[] { accepted.ReportId }, StoredIds(scope));
    }

    [Fact]
    public void EqualEventTimesUseStableFilenameOrderForEviction()
    {
        using var scope = new StoreScope();
        scope.Options.MaximumFiles = 2;
        var template = Report() with { OccurredAtUnixMs = Now.AddHours(-1).ToUnixTimeMilliseconds(),
            InstallationId = Guid.Parse("a1100000-1111-4111-8111-111111111111") };
        var first = template with { ReportId = Guid.Parse("b1100000-1111-4111-8111-111111111111") };
        var second = template with { ReportId = Guid.Parse("c1100000-1111-4111-8111-111111111111") };
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(second));
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(first));
        var latest = Report();
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.NewStore().TryWrite(latest));
        Assert.Equal(new[] { second.ReportId, latest.ReportId }.Order(), StoredIds(scope).Order());
    }

    [Fact]
    public void UnownedFileCountPreventsAdmissionWithoutDeletingOwnedReport()
    {
        using var scope = new StoreScope();
        var accepted = Report();
        Assert.Equal(ClientErrorReportWriteResult.Stored, scope.Store.TryWrite(accepted));
        var misleading = Path.Combine(scope.Directory, $"lfce1-{Now.ToUnixTimeMilliseconds():D13}-{Guid.NewGuid():N}-{Guid.NewGuid():N}.json");
        File.WriteAllText(misleading, "not an owned report");
        var before = scope.ReportFiles.ToDictionary(path => path, File.ReadAllText);
        scope.Options.MaximumFiles = 1;
        Assert.Equal(ClientErrorReportWriteResult.Unavailable, scope.NewStore().TryWrite(Report()));
        Assert.Equal(before.Keys.Order(), scope.ReportFiles.Order());
        foreach (var pair in before) Assert.Equal(pair.Value, File.ReadAllText(pair.Key));
    }

    private static long Charge(ClientErrorReport report) => ClientErrorReportStore.PerFileReserveBytes +
        JsonSerializer.SerializeToUtf8Bytes(new StoredClientErrorReport(Now.ToUnixTimeMilliseconds(), report)).LongLength;

    private static Guid[] StoredIds(StoreScope scope) => scope.ReportFiles
        .Where(path => Path.GetFileName(path).StartsWith("lfce1-", StringComparison.Ordinal))
        .Select(path => JsonSerializer.Deserialize<StoredClientErrorReport>(File.ReadAllBytes(path))!.Report.ReportId).ToArray();

    [Fact]
    public void FilesystemErrorsAndFullDirectoryRemainFailClosed()
    {
        using var scope = new StoreScope();
        Directory.CreateDirectory(scope.Root);
        File.WriteAllText(scope.Directory, "keep");
        Assert.False(scope.Store.Cleanup());
        Assert.Equal(ClientErrorReportWriteResult.Unavailable, scope.Store.TryWrite(Report()));
        Assert.Equal("keep", File.ReadAllText(scope.Directory));
        File.Delete(scope.Directory);
        var failing = new ClientErrorReportStore(scope.Options, Path.Combine(scope.Root, "wwwroot"), scope.Clock,
            _ => throw new IOException("synthetic IO fault"));
        Assert.False(failing.Cleanup());
        Assert.Equal(ClientErrorReportWriteResult.Unavailable, failing.TryWrite(Report()));
    }

    [Fact]
    public void BadDiagnosticsBindingDoesNotThrowOrEnableReceiver()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ClientErrorReports:Enabled"] = "true",
            ["ClientErrorReports:MaximumFiles"] = "not-an-integer"
        }).Build();
        var services = new ServiceCollection();
        services.AddClientErrorReports(configuration);
        using var provider = services.BuildServiceProvider();
        Assert.False(provider.GetRequiredService<ClientErrorReportOptions>().IsValid());
    }

    [Fact]
    public void DirectoryLinksAreRejectedWithoutWritingThroughThem()
    {
        using var scope = new StoreScope();
        var target = Path.Combine(scope.Root, "target");
        Directory.CreateDirectory(target);
        var link = Path.Combine(scope.Root, "linked");
        try { Directory.CreateSymbolicLink(link, target); }
        catch (UnauthorizedAccessException) { return; } // Windows without symlink privilege.
        catch (IOException) { return; }
        try
        {
            scope.Options.StorageDirectory = link;
            Assert.Equal(ClientErrorReportWriteResult.Unavailable, scope.NewStore().TryWrite(Report()));
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void RateStateStaysFixedAcrossManyAddressesAndHonorsGlobalQuota()
    {
        using var scope = new StoreScope();
        scope.Options.PerIpRequestsPerMinute = 2;
        scope.Options.GlobalRequestsPerMinute = 5;
        var limiter = new ClientErrorReportRateLimiter(scope.Options, scope.Clock);
        Assert.True(limiter.TryAcquire(IPAddress.Loopback));
        Assert.True(limiter.TryAcquire(IPAddress.Loopback));
        Assert.False(limiter.TryAcquire(IPAddress.Loopback));
        var accepted = 2;
        for (var index = 0; index < 10_000; index++)
            if (limiter.TryAcquire(new IPAddress((long)index + 1000))) accepted++;
        Assert.Equal(5, accepted);
        Assert.Equal(scope.Options.RateBucketCount, limiter.BucketCount);
        scope.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(limiter.TryAcquire(IPAddress.Loopback));
    }

    [Fact]
    public void ConfigurationAllowsThreeGiBBudgetWithoutFixedFreeSpaceFloor()
    {
        Assert.True(new ClientErrorReportOptions { MinimumFreeBytes = 0 }.IsValid());
        Assert.False(new ClientErrorReportOptions { MinimumFreeBytes = -1 }.IsValid());
        Assert.Equal(3L * 1024 * 1024 * 1024, new ClientErrorReportOptions().MaximumStorageBytes);
        Assert.False(new ClientErrorReportOptions { MaximumStorageBytes = ClientErrorReportOptions.DefaultStorageBudgetBytes + 1 }.IsValid());
        Assert.False(new ClientErrorReportOptions { RateBucketCount = int.MaxValue }.IsValid());
        Assert.False(new ClientErrorReportOptions { MaximumInFlight = 1000 }.IsValid());
        Assert.False(new ClientErrorReportOptions { CleanupIntervalSeconds = 61 }.IsValid());
        Assert.False(new ClientErrorReportOptions { Enabled = true, StorageDirectory = "relative" }.IsValid());
        Assert.False(new ClientErrorReportOptions { MaximumStorageBytes = long.MaxValue }.IsValid());
    }

    [Fact]
    public async Task AuthenticatedHttpRoutesAcceptLargeEncryptedLogsAndRejectInvalidSessionAndLimits()
    {
        using var scope = new StoreScope();
        using var factory = scope.CreateAuthenticatedServer();
        using var client = factory.CreateClient(); // In-process HTTP through the application's actual routes.
        var players = factory.Services.GetRequiredService<IPlayerStore>();
        var player = await players.GetOrCreatePendingAsync("diagnostic-http", default);
        player = await players.LoginAsync(player.UserId, default);
        var report = Report() with { OccurredAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        var log = "中文日志\"\\\n".PadRight(32768, 'x');
        foreach (var prefix in new[] { "/api", "/api0000" })
        {
            using var accepted = await Post(prefix, EncryptedDiagnostic(player, report, log,
                innerBytes: AuthenticatedClientDiagnosticFlow.MaximumInnerBodyBytes, escapeCiphertext: true));
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            var envelope = JsonNode.Parse(await accepted.Content.ReadAsStringAsync())!;
            var plaintext = new ProtocolCrypto(TestMessageCipher.Instance).Decrypt(envelope["body"]!.GetValue<string>(), player.CryptoKey);
            Assert.True(JsonNode.Parse(plaintext)!["accepted"]!.GetValue<bool>());
        }
        var stored = JsonSerializer.Deserialize<StoredClientErrorReport>(File.ReadAllBytes(Assert.Single(scope.ReportFiles)))!;
        Assert.Equal(player.UserId, stored.Diagnostic!.UserId);
        Assert.Equal(log, stored.Diagnostic.Log);

        await Rejected(EncryptedDiagnostic(player, report, log, session: "invalid"), "unauthorized");
        await Rejected(EncryptedDiagnostic(player, report, new string('x', 32769)), "invalid_client_diagnostic");
        await Rejected(EncryptedDiagnostic(player, report, log,
            innerBytes: AuthenticatedClientDiagnosticFlow.MaximumInnerBodyBytes + 1), "invalid_client_diagnostic");
        await Rejected(new string(' ', AuthenticatedClientDiagnosticFlow.MaximumRequestBodyBytes + 1), "request_too_large");
        Assert.Single(scope.ReportFiles);

        Task<HttpResponseMessage> Post(string prefix, string payload) =>
            client.PostAsync(prefix + "/diagnostics/report", new StringContent(payload, Encoding.UTF8, "application/json"));
        async Task Rejected(string payload, string code)
        {
            using var response = await Post("/api0000", payload);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            Assert.Equal(code, envelope["error"]!["code"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task AuthenticatedHttpRouteHasNoFrequencyQuotaAndReleasesStorageSlot(string prefix)
    {
        using var scope = new StoreScope();
        using var factory = scope.CreateAuthenticatedServer(perIpLimit: 2);
        using var client = factory.CreateClient();
        var players = factory.Services.GetRequiredService<IPlayerStore>();
        var player = await players.GetOrCreatePendingAsync("diagnostic-throttle", default);
        player = await players.LoginAsync(player.UserId, default);
        var report = Report() with { OccurredAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        var receiver = factory.Services.GetRequiredService<ClientErrorReportReceiver>();
        Assert.True(receiver.TryAcquireInFlight());
        try
        {
            using var busy = await Post();
            await AssertReceipt(busy, false);
            Assert.Empty(scope.ReportFiles);
        }
        finally { receiver.ReleaseInFlight(); }
        using var accepted = await Post();
        await AssertReceipt(accepted, true);
        Assert.True(receiver.TryAcquireInFlight());
        receiver.ReleaseInFlight();
        for (var index = 0; index < 8; index++)
        {
            using var continued = await Post();
            await AssertReceipt(continued, true);
        }
        Assert.Equal(9, scope.ReportFiles.Length);
        using var invalidSession = await client.PostAsync(prefix + "/diagnostics/report",
            new StringContent(EncryptedDiagnostic(player, report, "已脱敏日志", session: "invalid"),
                Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, invalidSession.StatusCode);
        Assert.Equal("unauthorized", JsonNode.Parse(await invalidSession.Content.ReadAsStringAsync())!
            ["error"]!["code"]!.GetValue<string>());
        Assert.Equal(9, scope.ReportFiles.Length);
        using var invalidBody = await client.PostAsync(prefix + "/diagnostics/report",
            new StringContent(EncryptedDiagnostic(player, report, new string('x', 32769)),
                Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, invalidBody.StatusCode);
        Assert.Equal("invalid_client_diagnostic", JsonNode.Parse(await invalidBody.Content.ReadAsStringAsync())!
            ["error"]!["code"]!.GetValue<string>());
        Assert.Equal(9, scope.ReportFiles.Length);
        Assert.True(receiver.TryAcquireInFlight());
        receiver.ReleaseInFlight();

        async Task AssertReceipt(HttpResponseMessage response, bool expected)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            Assert.Null(envelope["error"]);
            var ciphertext = envelope["body"]!.GetValue<string>();
            Assert.Equal(new ProtocolCrypto(TestMessageCipher.Instance).ComputeHash(ciphertext), envelope["header"]!["hash"]!.GetValue<string>());
            var plaintext = new ProtocolCrypto(TestMessageCipher.Instance).Decrypt(ciphertext, player.CryptoKey);
            Assert.Equal(expected, JsonNode.Parse(plaintext)!["accepted"]!.GetValue<bool>());
        }

        Task<HttpResponseMessage> Post() => client.PostAsync(prefix + "/diagnostics/report",
            new StringContent(EncryptedDiagnostic(player, report with { ReportId = Guid.NewGuid() }, "已脱敏日志"),
                Encoding.UTF8, "application/json"));
    }

    private static string EncryptedDiagnostic(PlayerRecord player, ClientErrorReport report, string log,
        string? session = null, int? innerBytes = null, bool escapeCiphertext = false)
    {
        var inner = new JsonObject
        {
            ["report"] = JsonSerializer.SerializeToNode(report), ["kind"] = "error", ["exception"] = "unknown",
            ["frames"] = new JsonArray(), ["log"] = log
        }.ToJsonString();
        if (innerBytes is { } length)
            inner += new string(' ', length - Encoding.UTF8.GetByteCount(inner));
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var ciphertext = crypto.Encrypt(inner, player.CryptoKey);
        var header = JsonSerializer.Serialize(new ProtocolHeader
        {
            UserId = player.UserId.ToString(), AccessToken = player.AccessToken, SessionId = session ?? player.SessionId,
            CryptoKey = player.CryptoKey, Hash = crypto.ComputeHash(ciphertext), AppVersion = "7.4.0"
        });
        var body = escapeCiphertext
            ? "\"" + string.Concat(ciphertext.Select(character => $"\\u{(int)character:x4}")) + "\""
            : JsonSerializer.Serialize(ciphertext);
        return "{\"header\":" + header + ",\"body\":" + body + "}";
    }

    [Fact]
    public async Task TestServerEndpointAcceptsAnonymousDuplicateAndRejectsMalformedOrOversizeBodies()
    {
        using var scope = new StoreScope();
        using var server = scope.CreateServer();
        using var client = server.CreateClient(); // In-process TestServer, no socket/network.
        var body = Serialize(Report());
        Assert.Equal(HttpStatusCode.NoContent, await Post(body));
        Assert.Equal(HttpStatusCode.NoContent, await Post(body));
        Assert.Single(scope.ReportFiles);
        Assert.Equal(HttpStatusCode.BadRequest, await Post(Encoding.UTF8.GetBytes("{")));
        var unknown = JsonNode.Parse(body)!.AsObject();
        unknown["message"] = "secret";
        Assert.Equal(HttpStatusCode.BadRequest, await Post(Encoding.UTF8.GetBytes(unknown.ToJsonString())));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Post(new byte[4097]));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Post(new byte[4097], chunked: true));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, await Post(body, encoding: "gzip"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, await Post(body, contentType: "text/plain"));
        Assert.Single(scope.ReportFiles);

        async Task<HttpStatusCode> Post(byte[] payload, bool chunked = false, string? encoding = null, string contentType = "application/json")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/diagnostics/v1/client-errors");
            request.Content = chunked ? new UnknownLengthContent(payload) : new ByteArrayContent(payload);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
            if (encoding is not null) request.Content.Headers.ContentEncoding.Add(encoding);
            if (chunked) request.Headers.TransferEncodingChunked = true;
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }
    }

    [Fact]
    public async Task EndpointIsDisabledByDefaultAndDiskFailuresDoNotEscape()
    {
        using var scope = new StoreScope();
        scope.Options.Enabled = false;
        using (var server = scope.CreateServer())
        using (var client = server.CreateClient())
        using (var response = await client.PostAsync("/diagnostics/v1/client-errors", new ByteArrayContent(Serialize(Report()))))
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        scope.Options.Enabled = true;
        scope.FreeBytes = 0;
        using var failingServer = scope.CreateServer();
        using var failingClient = failingServer.CreateClient();
        using var content = new ByteArrayContent(Serialize(Report()));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using var failed = await failingClient.PostAsync("/diagnostics/v1/client-errors", content);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Empty(scope.ReportFiles);
    }

    [Fact]
    public async Task AnonymousDiagnosticUploadsHaveNoFrequencyQuotaForEitherProxyPath()
    {
        using var scope = new StoreScope();
        scope.Options.PerIpRequestsPerMinute = 1;
        var trustedProxy = IPAddress.Parse("192.0.2.1");
        using (var server = scope.CreateServer(trustedProxy, trustedProxy))
        using (var client = server.CreateClient())
        {
            Assert.Equal(HttpStatusCode.NoContent, await Send(client, "203.0.113.1"));
            Assert.Equal(HttpStatusCode.NoContent, await Send(client, "203.0.113.2"));
            Assert.Equal(HttpStatusCode.NoContent, await Send(client, "203.0.113.1"));
        }
        using var untrustedServer = scope.CreateServer(IPAddress.Parse("192.0.2.99"), trustedProxy);
        using var untrustedClient = untrustedServer.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, await Send(untrustedClient, "203.0.113.3"));
        Assert.Equal(HttpStatusCode.NoContent, await Send(untrustedClient, "203.0.113.4"));

        static async Task<HttpStatusCode> Send(HttpClient client, string forwardedFor)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/diagnostics/v1/client-errors")
            { Content = new ByteArrayContent(Serialize(Report())) };
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            request.Headers.Add("X-Forwarded-For", forwardedFor);
            request.Headers.Add("X-Forwarded-Proto", "https");
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }
    }

    [Fact]
    public async Task ReceiverRejectsLyingContentLengthAndReleasesInFlightSlot()
    {
        using var scope = new StoreScope();
        var receiver = new ClientErrorReportReceiver(scope.Options, scope.Store, scope.Clock);
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = 1;
        context.Request.Body = new MemoryStream(new byte[4097]);
        await receiver.HandleAsync(context);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, context.Response.StatusCode);
        Assert.Empty(scope.ReportFiles);
        var next = new DefaultHttpContext();
        next.Request.ContentType = "application/json";
        next.Request.Body = new MemoryStream(Serialize(Report()));
        await receiver.HandleAsync(next);
        Assert.Equal(StatusCodes.Status204NoContent, next.Response.StatusCode);
    }

    [Fact]
    public async Task SlowBodyCannotExceedInFlightLimitAndCancellationReleasesSlot()
    {
        using var scope = new StoreScope();
        scope.Options.MaximumInFlight = 1;
        var receiver = new ClientErrorReportReceiver(scope.Options, scope.Store, scope.Clock);
        using var cancellation = new CancellationTokenSource();
        var slow = new DefaultHttpContext { RequestAborted = cancellation.Token };
        slow.Request.ContentType = "application/json";
        slow.Request.Body = new CancelledBodyStream();
        var pending = receiver.HandleAsync(slow);
        Assert.False(pending.IsCompleted);
        var busy = new DefaultHttpContext();
        busy.Request.ContentType = "application/json";
        busy.Request.Body = new MemoryStream(Serialize(Report()));
        await receiver.HandleAsync(busy);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, busy.Response.StatusCode);
        cancellation.Cancel();
        await pending;
        var next = new DefaultHttpContext();
        next.Request.ContentType = "application/json";
        next.Request.Body = new MemoryStream(Serialize(Report()));
        await receiver.HandleAsync(next);
        Assert.Equal(StatusCodes.Status204NoContent, next.Response.StatusCode);
    }

    private static ClientErrorReport Report() => new(1, Guid.NewGuid(), Guid.NewGuid(), Now.ToUnixTimeMilliseconds(),
        "1.9.6", "error-reports-v1", "ui", "E101", "none", 10, false);
    private static byte[] Serialize(ClientErrorReport report) => JsonSerializer.SerializeToUtf8Bytes(report);

    private sealed class StoreScope : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.Combine(Path.GetTempPath(), "LostFlagClientErrorTests"),
            Guid.NewGuid().ToString("N"));
        public string Directory => Path.Combine(Root, "private");
        public ClientErrorReportOptions Options { get; }
        public ManualClock Clock { get; } = new(Now);
        public long FreeBytes { get; set; } = long.MaxValue;
        public ClientErrorReportStore Store { get; }
        public string[] ReportFiles => System.IO.Directory.Exists(Directory)
            ? System.IO.Directory.GetFiles(Directory) : [];

        public StoreScope()
        {
            Options = new ClientErrorReportOptions
            {
                Enabled = true, StorageDirectory = Directory, GlobalRequestsPerMinute = 600,
                PerIpRequestsPerMinute = 60
            };
            Store = NewStore();
        }
        public ClientErrorReportStore NewStore() => new(Options, Path.Combine(Root, "wwwroot"), Clock, _ => FreeBytes);
        public Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> CreateAuthenticatedServer(int perIpLimit = 60) =>
            new ServerProtectionTests.ProtectionFactory().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("ClientErrorReports:Enabled", "true");
                builder.UseSetting("ClientErrorReports:StorageDirectory", Directory);
                builder.UseSetting("ClientErrorReports:PerIpRequestsPerMinute", perIpLimit.ToString());
                builder.UseSetting("ClientErrorReports:GlobalRequestsPerMinute", "60");
                builder.UseSetting("ClientErrorReports:MaximumInFlight", "1");
                builder.UseSetting("ServerProtection:Enabled", "false");
                builder.UseSetting("ServerProtection:MinimumClientVersionCode", "0");
                builder.UseSetting("ServerProtection:RequireEncryptedApiTransport", "false");
            });
        public TestServer CreateServer(IPAddress? socketPeer = null, IPAddress? trustedProxy = null) => new(new WebHostBuilder()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddSingleton(new ClientErrorReportReceiver(Options, Store, Clock));
            })
            .Configure(app =>
            {
                if (socketPeer is not null)
                {
                    app.Use((context, next) => { context.Connection.RemoteIpAddress = socketPeer; return next(context); });
                    var forwarding = new ForwardedHeadersOptions
                    {
                        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
                        ForwardLimit = 1, RequireHeaderSymmetry = true
                    };
                    forwarding.KnownNetworks.Clear();
                    forwarding.KnownProxies.Clear();
                    if (trustedProxy is not null) forwarding.KnownProxies.Add(trustedProxy);
                    app.UseForwardedHeaders(forwarding);
                }
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapClientErrorReports());
            }));
        public void Dispose()
        {
            if (System.IO.Directory.Exists(Root)) System.IO.Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        private long _timestamp;
        public override DateTimeOffset GetUtcNow() => _now;
        public override long GetTimestamp() => _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan interval) { _now += interval; _timestamp += interval.Ticks; }
    }

    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    private sealed class CancelledBodyStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
