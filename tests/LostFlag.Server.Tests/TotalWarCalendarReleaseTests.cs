using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Resources;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class TotalWarCalendarReleaseTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("missing-source")]
    [InlineData("same-version")]
    [InlineData("wrong-table")]
    public void PriorEventStageAssociationUrlRequiresLoadedNewerSource(string change)
    {
        using var fixture = new Fixture();
        fixture.EnableEventWindows(false, false);
        var retained = fixture.AddRetained(1);
        var prior = retained[0]!.DeepClone().AsObject();
        prior["file_name"] = "event_stages";
        prior["remote_path"] = "Master/event_stages_9000.pack";
        retained.Add(prior);
        var source = prior.DeepClone().AsObject();
        source["package_version"] = "12000";
        source["remote_path"] = "Master/event_stages_12000.pack";
        var sources = fixture.Packages(0).Deserialize<List<ResourcePackage>>()!;
        if (change != "missing-source") sources.Add(source.Deserialize<ResourcePackage>()!);
        if (change == "same-version")
        {
            prior["package_version"] = "12000";
            prior["remote_path"] = "Master/event_stages_12000.pack";
        }
        if (change == "wrong-table")
        {
            prior["file_name"] = "unapproved";
            prior["remote_path"] = "Master/unapproved_9000.pack";
        }
        fixture.Save();
        if (change != "valid")
        {
            Assert.Throws<InvalidDataException>(() => fixture.LoadWithSources(sources));
            return;
        }
        var release = fixture.LoadWithSources(sources);
        Assert.True(release.TryGetStaticFile("Master/event_stages_9000.pack", out _));
        Assert.All(Enumerable.Range(0, release.StateCount), epoch =>
            Assert.DoesNotContain(release.GetPackages(epoch), p => p.FileName == "event_stages"));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("unflagged")]
    [InlineData("no-raid")]
    [InlineData("source-missing")]
    [InlineData("state-missing")]
    public void RaidTicketConnectionTableRequiresExplicitFlagAndExactBindings(string change)
    {
        using var fixture = new Fixture();
        fixture.EnableRaidWindows();
        fixture.Document["include_raid_ticket_connections"] = true;
        const string name = "event_top_group_connections";
        foreach (var state in fixture.States)
        {
            var package = state!["resources"]![0]!.DeepClone().AsObject();
            package["file_name"] = name;
            package["remote_path"] = $"Master/{name}_10000.pack";
            var raw = System.Text.Encoding.UTF8.GetBytes(name);
            var storage = $"packs/{name}.pack";
            File.WriteAllBytes(Path.Combine(fixture.Root, storage), raw);
            package["storage_path"] = storage;
            package["archive_member"] = $"fixture/files/dl/{storage}";
            package["file_size"] = raw.Length;
            package["file_hash"] = Convert.ToHexString(SHA512.HashData(raw)).ToLowerInvariant();
            state["resources"]!.AsArray().Add(package);
        }
        fixture.Document["source_packages"] = fixture.Packages(0).DeepClone();
        var sources = fixture.Packages(0).Deserialize<List<ResourcePackage>>()!;
        if (change == "unflagged") fixture.Document.Remove("include_raid_ticket_connections");
        if (change == "no-raid") fixture.Document["include_raid_windows"] = false;
        if (change == "source-missing") sources.RemoveAll(p => p.FileName == name);
        if (change == "state-missing") fixture.Packages(1).RemoveAt(fixture.Packages(1).Count - 1);
        fixture.Save();
        TotalWarCalendarRelease Load() => fixture.LoadWithRaidSources(sources, Fixture.Anchor.AddMonths(1),
            DateTimeOffset.Parse("2024-01-01T00:00:00+09:00"));
        if (change != "valid") { Assert.Throws<InvalidDataException>(Load); return; }
        var release = Load();
        Assert.All(Enumerable.Range(0, release.StateCount), epoch =>
            Assert.True(release.TryGetApprovedSource(release.GetPackages(epoch).Single(p => p.FileName == name), out _)));
        var clock = new MutableClock { Now = Fixture.Anchor.AddMonths(1) };
        Assert.Contains(fixture.CreateCatalog(clock, new HttpContextAccessor(), new GameplayPublicationOptions
        {
            EnforceWindow = true, EnableRaid = true, EnableRaidMonthlyCalendar = true,
            StartsAtUtc = Fixture.Anchor, RaidSequenceStartAtUtc = Fixture.Anchor.AddMonths(1)
        }, new LostFlagOptions { CompatibilityServerTime = DateTimeOffset.Parse("2024-01-01T00:00:00+09:00") })
            .GetDownloadPackages(false), p => p.FileName == name);
    }

    [Fact]
    public void ExtendedRaidDeadlineRequiresExactOperatorBindingAndCompleteMonthlyWindows()
    {
        using var fixture = new Fixture();
        var end = Fixture.Anchor.AddMonths(2).AddDays(5);
        fixture.EnableRaidWindows(end);
        var sources = fixture.Packages(0).Deserialize<List<ResourcePackage>>()!;
        var anchor = Fixture.Anchor.AddMonths(1);
        var origin = DateTimeOffset.Parse("2024-01-01T00:00:00+09:00");
        Assert.Throws<InvalidDataException>(() => fixture.LoadWithRaidSources(sources, anchor, origin));
        Assert.Throws<InvalidDataException>(() => fixture.LoadWithRaidSources(sources, anchor, origin, end.AddSeconds(1)));
        var release = fixture.LoadWithRaidSources(sources, anchor, origin, end);
        Assert.Equal(13, release.GetPackages(0).Count);
        fixture.Document["raid_windows"]![1]!["starts_at_utc"] = end.AddSeconds(1);
        fixture.Save();
        Assert.Throws<InvalidDataException>(() => fixture.LoadWithRaidSources(sources, anchor, origin, end));
    }
    [Theory]
    [InlineData("valid")]
    [InlineData("anchor")]
    [InlineData("clock")]
    [InlineData("missing-table")]
    [InlineData("order")]
    [InlineData("grace")]
    [InlineData("missing-boundary")]
    [InlineData("flag")]
    public void RaidCalendarRequiresEveryPeriodAndExactCumulativeClockBindings(string change)
    {
        using var fixture = new Fixture();
        fixture.EnableRaidWindows();
        var anchor = Fixture.Anchor.AddMonths(1);
        var origin = DateTimeOffset.Parse("2024-01-01T00:00:00+09:00");
        var sources = fixture.Packages(0).Deserialize<List<ResourcePackage>>()!;
        switch (change)
        {
            case "anchor": anchor = anchor.AddSeconds(1); break;
            case "clock": origin = origin.AddSeconds(1); break;
            case "missing-table": fixture.Packages(0).RemoveAt(fixture.Packages(0).Count - 1); break;
            case "order": fixture.Document["raid_windows"]![1]!["raid_id"] = 1; break;
            case "grace": fixture.Document["raid_windows"]![16]!["exchange_ends_at_utc"] = anchor.AddMonths(17).AddDays(7); break;
            case "missing-boundary": fixture.Document["raid_windows"]![0]!["starts_at_utc"] = anchor.AddTicks(1); break;
            case "flag": fixture.Document["include_raid_windows"] = false; break;
        }
        fixture.Save();
        TotalWarCalendarRelease Load() => fixture.LoadWithRaidSources(sources, anchor, origin);
        if (change != "valid")
        {
            Assert.Throws<InvalidDataException>(Load);
            return;
        }
        var release = Load();
        Assert.Equal(13, release.GetPackages(0).Count);
        var end = anchor.AddMonths(17).AddDays(11);
        Assert.Equal(release.StateCount - 2, release.SelectEpoch(end.AddTicks(-1), 0));
        Assert.Equal(release.StateCount - 1, release.SelectEpoch(end, 0));
        foreach (var table in new[] { "raids", "items" })
            Assert.True(release.TryGetApprovedSource(release.GetPackages(0).Single(p => p.FileName == table), out _));
        var clock = new MutableClock { Now = anchor };
        var catalog = fixture.CreateCatalog(clock, new HttpContextAccessor(), new GameplayPublicationOptions
        {
            EnforceWindow = true, EnableRaid = true, EnableRaidMonthlyCalendar = true,
            StartsAtUtc = Fixture.Anchor, RaidSequenceStartAtUtc = anchor
        }, new LostFlagOptions { CompatibilityServerTime = origin });
        Assert.Equal(13, catalog.GetDownloadPackages(false).Count);
    }

    [Fact]
    public void VerifiedIdenticalCalendarBytesReuseOnlyTheirBoundSourceVersion()
    {
        using var fixture = new Fixture();
        fixture.EnableEventWindows(true, true);
        var sources = fixture.Packages(0).Deserialize<List<ResourcePackage>>()!;
        var source = sources.Single(p => p.FileName == "totalwars");
        source.IdenticalBaseVersion = "9000";
        var index = fixture.Packages(0).Select(p => p!["file_name"]!.ToString()).ToList().IndexOf("totalwars");
        fixture.Packages(1)[index] = fixture.Packages(0)[index]!.DeepClone();
        var changed = fixture.Packages(2)[index]!.AsObject();
        byte[] different = [9, 8, 7];
        File.WriteAllBytes(Path.Combine(fixture.Root, "packs/changed.pack"), different);
        changed["storage_path"] = "packs/changed.pack";
        changed["file_size"] = different.Length;
        changed["file_hash"] = Convert.ToHexString(SHA512.HashData(different)).ToLowerInvariant();
        fixture.Save();
        var release = fixture.LoadWithSources(sources);
        Assert.Equal("9000", release.GetPackages(0).Single(p => p.FileName == "totalwars").IdenticalBaseVersion);
        Assert.Equal("9000", release.GetPackages(1).Single(p => p.FileName == "totalwars").IdenticalBaseVersion);
        Assert.Null(release.GetPackages(2).Single(p => p.FileName == "totalwars").IdenticalBaseVersion);
        Assert.Null(fixture.Load().GetPackages(0).Single(p => p.FileName == "totalwars").IdenticalBaseVersion);
    }

    [Theory]
    [InlineData(false, false, 11)]
    [InlineData(false, true, 12)]
    [InlineData(true, false, 16)]
    [InlineData(true, true, 17)]
    public void OptionalEventTablesHaveExactSourceBindings(bool includeGacha, bool includeDrops, int count)
    {
        using var fixture = new Fixture();
        fixture.EnableEventWindows(includeGacha, includeDrops);
        var sources = fixture.Packages(0).Deserialize<List<ResourcePackage>>()!;
        var release = fixture.LoadWithSources(sources);
        Assert.Equal(count, sources.Count);
        for (var epoch = 0; epoch < release.StateCount; epoch++)
        {
            Assert.Equal(count, release.GetPackages(epoch).Count);
            Assert.Equal(sources.Select(p => p.FileName).Order(),
                release.GetPackages(epoch).Select(p => p.FileName).Order());
            Assert.All(release.GetPackages(epoch), p =>
            {
                Assert.True(release.TryGetApprovedSource(p, out var source));
                Assert.True(JsonNode.DeepEquals(
                    JsonSerializer.SerializeToNode(sources.Single(s => s.FileName == p.FileName)),
                    JsonSerializer.SerializeToNode(source)));
            });
        }
        foreach (var source in sources)
        {
            var missing = sources.Where(p => p.FileName != source.FileName).ToArray();
            Assert.Throws<InvalidDataException>(() => fixture.LoadWithSources(missing));
            var changed = fixture.Packages(0).DeepClone().AsArray();
            changed.Single(p => p!["file_name"]!.ToString() == source.FileName)!["file_hash"] = new string('0', 128);
            Assert.Throws<InvalidDataException>(() =>
                fixture.LoadWithSources(changed.Deserialize<List<ResourcePackage>>()!));
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("duplicate")]
    [InlineData("case")]
    [InlineData("source-missing")]
    [InlineData("source-extra")]
    [InlineData("source-duplicate")]
    [InlineData("unflagged-gacha")]
    [InlineData("unflagged-drop")]
    public void OptionalEventTablesRejectUnapprovedManifestShape(string change)
    {
        using var fixture = new Fixture();
        fixture.EnableEventWindows(true, true);
        var sources = fixture.Packages(0).Deserialize<List<ResourcePackage>>()!;
        var packages = fixture.Packages(12);
        var bindings = fixture.Document["source_packages"]!.AsArray();
        switch (change)
        {
            case "missing": packages.RemoveAt(packages.Count - 1); break;
            case "extra": packages.Add(fixture.Package(12).DeepClone()); packages[^1]!["file_name"] = "items"; break;
            case "duplicate": packages[^1] = packages[0]!.DeepClone(); break;
            case "case": packages[^1]!["file_name"] = "Gacha_prizes"; break;
            case "source-missing": bindings.RemoveAt(bindings.Count - 1); break;
            case "source-extra": bindings.Add(bindings[0]!.DeepClone()); break;
            case "source-duplicate": bindings[^1] = bindings[0]!.DeepClone(); break;
            case "unflagged-gacha": fixture.Document["include_gacha_tables"] = false; break;
            case "unflagged-drop": fixture.Document["include_drop_previews"] = false; break;
        }
        fixture.Save();
        Assert.Throws<InvalidDataException>(() => fixture.LoadWithSources(sources));
    }

    [Theory]
    [InlineData("include_gacha_tables")]
    [InlineData("include_drop_previews")]
    public void OptionalEventTablesRequireEventWindows(string flag)
    {
        using var fixture = new Fixture();
        fixture.EnableMissionWindows();
        fixture.Document[flag] = true;
        fixture.Save();
        Assert.Contains("requires event windows", Assert.Throws<InvalidDataException>(() => fixture.Load()).Message);
    }

    [Theory]
    [InlineData(100, 100)]
    [InlineData(1000, 101)]
    [InlineData(1000, 256)]
    public void CalendarStateLimitsKeepBoundaryEpochsAndVersionsConsistent(int stride, int stateCount)
    {
        using var fixture = new Fixture();
        fixture.EnableEventWindows(true, true, stride, stateCount, 48);
        var sources = fixture.Packages(0).Deserialize<List<ResourcePackage>>()!;
        var release = fixture.LoadWithSources(sources);
        Assert.Equal(stride, release.ResourceVersionStride);
        Assert.Equal(stateCount, release.StateCount);
        var boundaries = fixture.Document["boundaries_utc"]!.Deserialize<DateTimeOffset[]>()!;
        long previousVersion = -1;
        for (var epoch = 0; epoch < stateCount; epoch++)
        {
            var now = epoch == 0 ? Fixture.Anchor.AddTicks(-1) : boundaries[epoch - 1];
            Assert.Equal(epoch, release.SelectEpoch(now, 0));
            if (epoch > 0) Assert.Equal(epoch - 1, release.SelectEpoch(now.AddTicks(-1), 0));
            var version = long.Parse(TotalWarCalendarRelease.EffectiveResourceVersion("17", epoch, stateCount, stride));
            Assert.Equal(17L * stride + epoch, version);
            Assert.True(version > previousVersion);
            previousVersion = version;
            Assert.Equal(17, release.GetPackages(epoch).Count);
            Assert.All(release.GetPackages(epoch), p =>
            {
                Assert.True(release.TryGetStaticFile(p.RemotePath, out var file));
                Assert.Equal(p, file.Package);
                Assert.True(release.TryGetApprovedSource(p, out _));
            });
        }
        Assert.True(previousVersion < long.Parse(
            TotalWarCalendarRelease.EffectiveResourceVersion("18", 0, stateCount, stride)));
    }

    [Theory]
    [InlineData(100, 101, 1)]
    [InlineData(1000, 257, 1)]
    [InlineData(99, 13, 1)]
    [InlineData(1001, 13, 1)]
    [InlineData(1000, 13, 0)]
    [InlineData(1000, 13, 49)]
    public void CalendarRejectsStateStrideAndEventLimits(int stride, int stateCount, int eventCount)
    {
        using var fixture = new Fixture();
        fixture.EnableEventWindows(true, true, stride, stateCount, eventCount);
        Assert.Throws<InvalidDataException>(() => fixture.Load());
    }

    [Theory]
    [InlineData(100, 100, 99)]
    [InlineData(1000, 256, 100)]
    [InlineData(1000, 256, 255)]
    public void CatalogKeepsProtocolVersionAndPackagesInTheSameEpochAcrossRequestBoundary(
        int stride, int stateCount, int crossingEpoch)
    {
        using var fixture = new Fixture();
        fixture.EnableEventWindows(true, true, stride, stateCount);
        var boundary = fixture.Document["boundaries_utc"]!.Deserialize<DateTimeOffset[]>()![crossingEpoch - 1];
        var clock = new MutableClock { Now = boundary.AddTicks(-1) };
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var catalog = fixture.CreateCatalog(clock, accessor);
        var previous = catalog.GetProtocolResourceVersion("17");
        Assert.Equal((17L * stride + crossingEpoch - 1).ToString(), previous);
        Assert.All(catalog.GetDownloadPackages(false),
            p => Assert.Equal((10000 + crossingEpoch - 1).ToString(), p.PackageVersion));
        clock.Now = boundary;
        Assert.Equal(previous, catalog.GetProtocolResourceVersion("17"));
        Assert.All(catalog.GetDownloadPackages(false),
            p => Assert.Equal((10000 + crossingEpoch - 1).ToString(), p.PackageVersion));
        accessor.HttpContext = new DefaultHttpContext();
        Assert.Equal((17L * stride + crossingEpoch).ToString(), catalog.GetProtocolResourceVersion("17"));
        var packages = catalog.GetDownloadPackages(false);
        Assert.Equal(17, packages.Count);
        Assert.All(packages, p =>
        {
            Assert.Equal((10000 + crossingEpoch).ToString(), p.PackageVersion);
            Assert.True(catalog.TryGetCalendarSource(p, out var source));
            Assert.Equal("10000", source.PackageVersion);
            Assert.True(catalog.TryGetStaticFile(p.RemotePath, out var file));
            Assert.Equal(p, file.Package);
        });
        accessor.HttpContext = null;
    }

    [Theory]
    [InlineData(100, 100)]
    [InlineData(1000, 256)]
    public void ResourceVersionChecksTheStrideBoundaryAndOverflow(int stride, int stateCount)
    {
        Assert.Equal((17L * stride + stateCount - 1).ToString(),
            TotalWarCalendarRelease.EffectiveResourceVersion("17", stateCount - 1, stateCount, stride));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TotalWarCalendarRelease.EffectiveResourceVersion("17", stateCount, stateCount, stride));
        Assert.Throws<OverflowException>(() =>
            TotalWarCalendarRelease.EffectiveResourceVersion(long.MaxValue.ToString(), 0, stateCount, stride));
    }

    [Theory]
    [InlineData(100, 101)]
    [InlineData(1000, 257)]
    [InlineData(99, 13)]
    [InlineData(1001, 13)]
    public void ResourceVersionRejectsInvalidStrideOrStateCount(int stride, int stateCount) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TotalWarCalendarRelease.EffectiveResourceVersion("17", 0, stateCount, stride));

    [Theory]
    [InlineData("gachas", 100, false)]
    [InlineData("gacha_prizes", 255, false)]
    [InlineData("drop_boxes", 100, false)]
    [InlineData("gachas", 100, true)]
    [InlineData("drop_boxes", 255, true)]
    public void OptionalTableVersionsCannotRegressOrReplaceTheSameVersion(
        string table, int epoch, bool replaceSameVersion)
    {
        using var fixture = new Fixture();
        fixture.EnableEventWindows(true, true, 1000, 256);
        var previous = fixture.Packages(epoch - 1).Single(p => p!["file_name"]!.ToString() == table)!;
        var package = fixture.Packages(epoch).Single(p => p!["file_name"]!.ToString() == table)!;
        var version = replaceSameVersion ? previous["package_version"]!.ToString() : "9999";
        package["package_version"] = version;
        package["remote_path"] = $"Master/{table}_{version}.pack";
        if (replaceSameVersion) package["file_hash"] = new string('0', 128);
        fixture.Save();
        Assert.Contains("versions must increase", Assert.Throws<InvalidDataException>(() => fixture.Load()).Message);
    }

    [Fact]
    public void OptionalTablesReuseIdenticalDescriptorsAcrossTheHundredthEpoch()
    {
        using var fixture = new Fixture();
        fixture.EnableEventWindows(true, true, 1000, 256);
        fixture.States[100]!["resources"] = fixture.Packages(99).DeepClone();
        fixture.Save();
        var release = fixture.Load();
        Assert.All(release.GetPackages(100), p =>
        {
            Assert.Equal("10099", p.PackageVersion);
            Assert.True(release.TryGetStaticFile(p.RemotePath, out _));
        });
        Assert.All(release.GetPackages(101), p => Assert.Equal("10101", p.PackageVersion));
    }

    [Fact]
    public void OmittedStrideKeepsTheLegacyHundredStateResourceVersion()
    {
        using var fixture = new Fixture();
        fixture.EnableEventWindows(true, true, 100, 100);
        fixture.Document.Remove("resource_version_stride");
        fixture.Save();
        var release = fixture.Load();
        Assert.Equal(100, release.ResourceVersionStride);
        Assert.Equal(100, release.StateCount);
        Assert.Equal("1799", TotalWarCalendarRelease.EffectiveResourceVersion("17", 99, release.StateCount));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EventCalendarKeepsExactSourceBindingsAndGraceBoundary(bool omitBannerSource)
    {
        using var fixture = new Fixture();
        fixture.EnableMissionWindows();
        fixture.Document["include_event_windows"] = true;
        fixture.Document["event_windows"] = new JsonArray(new JsonObject
        {
            ["event_group_id"] = 5, ["starts_at_utc"] = Fixture.Anchor,
            ["ends_at_utc"] = Fixture.Anchor.AddMonths(1),
            ["exchange_ends_at_utc"] = Fixture.Anchor.AddMonths(1).AddDays(7)
        });
        foreach (var state in fixture.States.OfType<JsonObject>())
        {
            var epoch = state["epoch"]!.GetValue<int>();
            foreach (var name in new[] { "banners", "stages", "chapters", "episodes", "event_effectivenesses" })
            {
                var package = fixture.Package(epoch).DeepClone().AsObject();
                package["file_name"] = name;
                package["remote_path"] = $"Master/{name}_{package["package_version"]}.pack";
                fixture.Packages(epoch).Add(package);
            }
        }
        fixture.Document["source_packages"] = fixture.Packages(0).DeepClone();
        fixture.Save();
        var sources = fixture.Packages(0).Deserialize<List<ResourcePackage>>()!;
        if (omitBannerSource)
        {
            sources.RemoveAll(p => p.FileName == "banners");
            Assert.Throws<InvalidDataException>(() => fixture.LoadWithSources(sources));
            return;
        }
        var release = fixture.LoadWithSources(sources);
        var graceEnd = Fixture.Anchor.AddMonths(1).AddDays(7);
        Assert.Equal(11, release.GetPackages(1).Count);
        var stage = release.GetPackages(1).Single(p => p.FileName == "stages");
        Assert.True(release.TryGetApprovedSource(stage, out var approvedSource));
        Assert.Equal(sources.Single(p => p.FileName == "stages").FileHash, approvedSource.FileHash);
        var forgedJson = JsonSerializer.SerializeToNode(stage)!.AsObject();
        forgedJson["file_hash"] = new string('0', 128);
        var forged = forgedJson.Deserialize<ResourcePackage>()!;
        Assert.False(release.TryGetApprovedSource(forged, out _));
        Assert.Equal(release.SelectEpoch(graceEnd.AddTicks(-1), 99) + 1, release.SelectEpoch(graceEnd, 99));
        fixture.Document["event_windows"]![0]!["exchange_ends_at_utc"] = graceEnd.AddTicks(1);
        fixture.Save();
        Assert.Throws<InvalidDataException>(() => fixture.LoadWithSources(sources));
    }

    [Fact]
    public void MissionBoundariesUseRealUtcAndReuseUnchangedPackages()
    {
        using var fixture = new Fixture();
        fixture.EnableMissionWindows();
        var sources = fixture.Packages(0).Deserialize<List<ResourcePackage>>()!;
        var release = fixture.LoadWithSources(sources);
        var boundary = Fixture.Anchor.AddDays(3).AddTicks(1);
        Assert.Equal(13, release.StateCount);
        Assert.Equal(1, release.SelectEpoch(boundary.AddTicks(-1), 99));
        Assert.Equal(2, release.SelectEpoch(boundary, 99));
        Assert.Equal(2, release.SelectEpoch(boundary.AddTicks(1), 99));
        Assert.Equal(0, release.SelectEpoch(Fixture.Anchor.AddTicks(-1), 99));
        Assert.Equal(12, release.SelectEpoch(Fixture.Anchor.AddMonths(5).AddDays(7), 99));
        Assert.Equal("4712", TotalWarCalendarRelease.EffectiveResourceVersion("47", 12, release.StateCount));
        Assert.All(release.GetPackages(2), package =>
        {
            Assert.Contains(release.GetPackages(1), p => p.RemotePath == package.RemotePath);
            Assert.True(release.TryGetStaticFile(package.RemotePath, out _));
        });
        sources.RemoveAll(p => p.FileName == "missions");
        Assert.Throws<InvalidDataException>(() => fixture.LoadWithSources(sources));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("order")]
    [InlineData("offset")]
    [InlineData("anchor")]
    [InlineData("missing-month")]
    [InlineData("missing-state")]
    [InlineData("changed-reused-file")]
    public void MissionCalendarRejectsAmbiguousBoundariesAndReusedVersionChanges(string change)
    {
        using var fixture = new Fixture();
        fixture.EnableMissionWindows();
        var boundaries = fixture.Document["boundaries_utc"]!.AsArray();
        switch (change)
        {
            case "duplicate": boundaries[1] = boundaries[0]!.DeepClone(); break;
            case "order": boundaries[1] = Fixture.Anchor.AddMonths(2); break;
            case "offset": boundaries[1] = Fixture.Anchor.AddDays(3).ToOffset(TimeSpan.FromHours(9)); break;
            case "anchor": boundaries[0] = Fixture.Anchor.AddTicks(1); break;
            case "missing-month": boundaries[2] = Fixture.Anchor.AddMonths(1).AddTicks(1); break;
            case "missing-state": fixture.States.RemoveAt(12); break;
            case "changed-reused-file": fixture.Package(2)["file_hash"] = new string('0', 128); break;
        }
        fixture.Save();
        Assert.Throws<InvalidDataException>(() => fixture.Load());
    }

    [Fact]
    public void ShopCategoriesFollowEveryEpochAndRetainedLegacyDownloadsStayReadable()
    {
        using var fixture = new Fixture();
        var retained = fixture.AddRetained(12);
        fixture.Document["include_shop_categories"] = true;
        for (var epoch = 0; epoch < 12; epoch++)
        {
            var package = fixture.Package(epoch).DeepClone().AsObject();
            package["file_name"] = "shop_categories";
            package["remote_path"] = $"Master/shop_categories_{10000 + epoch}.pack";
            fixture.Packages(epoch).Add(package);
        }
        fixture.Document["source_packages"] = fixture.Packages(0).DeepClone();
        fixture.Save();
        var sources = fixture.Packages(0).Deserialize<List<ResourcePackage>>()!;
        var release = fixture.LoadWithSources(sources);
        for (var epoch = 0; epoch < 12; epoch++)
        {
            Assert.Equal(4, release.GetPackages(epoch).Count);
            var shop = Assert.Single(release.GetPackages(epoch), p => p.FileName == "shop_categories");
            Assert.True(release.TryGetStaticFile(shop.RemotePath, out _));
        }
        Assert.All(retained, p => Assert.True(release.TryGetStaticFile(p!["remote_path"]!.ToString(), out _)));
        sources.RemoveAll(p => p.FileName == "shop_categories");
        Assert.Throws<InvalidDataException>(() => fixture.LoadWithSources(sources));
        fixture.Packages(5).RemoveAt(3);
        fixture.Save();
        Assert.Throws<InvalidDataException>(() => fixture.Load());
    }

    [Fact]
    public void PreviousManifestFilesRemainReadableWithoutEnteringNewEpochsOrSourceBindings()
    {
        using var fixture = new Fixture();
        var retained = fixture.AddRetained(12);
        fixture.Document["source_packages"] = fixture.Packages(0).DeepClone();
        fixture.Save();
        var release = fixture.LoadWithSources(fixture.Packages(0).Deserialize<List<ResourcePackage>>()!);
        for (var epoch = 0; epoch < 12; epoch++)
        {
            Assert.Equal(3, release.GetPackages(epoch).Count);
            Assert.All(release.GetPackages(epoch), p => Assert.Equal((10000 + epoch).ToString(), p.PackageVersion));
            foreach (var item in retained)
            {
                Assert.True(release.TryGetStaticFile(item!["remote_path"]!.ToString(), out var file));
                Assert.Equal(item["package_version"]!.ToString(), file.Package.PackageVersion);
                Assert.Equal(new byte[] { 7, 8, 9 }, File.ReadAllBytes(file.AbsolutePath));
                Assert.DoesNotContain(release.GetPackages(epoch), p => p.RemotePath == file.Package.RemotePath);
            }
        }
    }

    [Fact]
    public void RevisedFutureEpochRetainsItsPreviousUrlWithoutAdvertisingIt()
    {
        using var fixture = new Fixture();
        var retained = fixture.AddRetained(1);
        for (var epoch = 0; epoch < 12; epoch++)
            foreach (var item in fixture.Packages(epoch))
            {
                var version = (10000 + epoch * 10).ToString();
                item!["package_version"] = version;
                item["remote_path"] = $"Master/{item["file_name"]}_{version}.pack";
            }
        var old = retained[0]!;
        old["package_version"] = "10005";
        old["remote_path"] = "Master/events_10005.pack";
        fixture.Save();
        var release = fixture.Load();
        Assert.True(release.TryGetStaticFile("Master/events_10005.pack", out var resource));
        Assert.Equal(new byte[] { 7, 8, 9 }, File.ReadAllBytes(resource.AbsolutePath));
        for (var epoch = 0; epoch < 12; epoch++)
            Assert.DoesNotContain(release.GetPackages(epoch), p => p.RemotePath == resource.Package.RemotePath);
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("size")]
    [InlineData("path")]
    [InlineData("table")]
    [InlineData("identity")]
    [InlineData("duplicate")]
    [InlineData("numeric-duplicate")]
    [InlineData("current-version")]
    [InlineData("future-version")]
    [InlineData("null-row")]
    [InlineData("null-list")]
    public void RetainedResourcesRejectCorruptionAndCannotOverrideTheCurrentRelease(string change)
    {
        using var fixture = new Fixture();
        var retained = fixture.AddRetained(1);
        var item = retained[0]!.AsObject();
        var path = Path.Combine(fixture.Root, item["storage_path"]!.ToString());
        switch (change)
        {
            case "hash": File.WriteAllBytes(path, [1, 2, 3]); break;
            case "size": File.WriteAllBytes(path, [1]); break;
            case "path": item["storage_path"] = "../outside.pack"; break;
            case "table": item["file_name"] = "items"; item["remote_path"] = "Master/items_9000.pack"; break;
            case "identity": item["package_type"] = "2"; break;
            case "duplicate": retained.Add(item.DeepClone()); break;
            case "numeric-duplicate":
                var duplicate = item.DeepClone().AsObject();
                duplicate["package_version"] = "09000";
                duplicate["remote_path"] = "Master/events_09000.pack";
                retained.Add(duplicate);
                break;
            case "current-version": item["package_version"] = "10000"; item["remote_path"] = "Master/events_10000.pack"; break;
            case "future-version": item["package_version"] = "20000"; item["remote_path"] = "Master/events_20000.pack"; break;
            case "null-row": retained[0] = null; break;
            case "null-list": fixture.Document["retained_resources"] = null; break;
        }
        fixture.Save();
        Assert.Throws<InvalidDataException>(() => fixture.Load());
    }

    [Fact]
    public void LaterCumulativeTableChangesCannotBeShadowedByAnOlderCalendar()
    {
        using var fixture = new Fixture();
        fixture.Document["source_packages"] = fixture.Packages(0).DeepClone();
        fixture.Save();
        var sources = fixture.Packages(0).Deserialize<List<ResourcePackage>>()!;
        fixture.LoadWithSources(sources);
        var changed = fixture.Packages(0).DeepClone().AsArray();
        changed[0]!["package_version"] = "10001";
        Assert.Throws<InvalidDataException>(() => fixture.LoadWithSources(changed.Deserialize<List<ResourcePackage>>()!));
    }
    [Fact]
    public void AllTwelveStatesKeepTheirPackagesDownloadable()
    {
        using var fixture = new Fixture();
        var release = fixture.Load();
        for (var epoch = 0; epoch < 12; epoch++)
        {
            var packages = release.GetPackages(epoch);
            Assert.Equal(3, packages.Count);
            Assert.Equal(new[] { "event_groups", "events", "totalwars" }, packages.Select(p => p.FileName).Order().ToArray());
            foreach (var package in packages)
            {
                Assert.True(release.TryGetStaticFile(package.RemotePath, out var file));
                Assert.Same(package, file.Package);
                Assert.Equal(package.FileSize, new FileInfo(file.AbsolutePath).Length);
                Assert.Equal(Path.Combine(fixture.Root, package.StoragePath.Replace('/', Path.DirectorySeparatorChar)), file.AbsolutePath);
            }
        }
        Assert.False(release.TryGetStaticFile("Master/absent_1.pack", out _));
    }

    [Fact]
    public void EpochSelectionDoesNotDependOnManifestArrayOrder()
    {
        using var fixture = new Fixture();
        var first = fixture.States[0]!.DeepClone();
        fixture.States.RemoveAt(0);
        fixture.States.Add(first);
        fixture.Save();
        var release = fixture.Load();
        Assert.All(release.GetPackages(0), p => Assert.Equal("10000", p.PackageVersion));
        Assert.All(release.GetPackages(11), p => Assert.Equal("10011", p.PackageVersion));
    }

    [Theory]
    [InlineData("scope")]
    [InlineData("format")]
    [InlineData("anchor")]
    [InlineData("anchor-offset")]
    [InlineData("missing-state")]
    [InlineData("duplicate-epoch")]
    [InlineData("invalid-epoch")]
    [InlineData("duplicate-table")]
    [InlineData("extra-table")]
    [InlineData("duplicate-remote")]
    public void RejectsUnapprovedManifestShape(string change)
    {
        using var fixture = new Fixture();
        switch (change)
        {
            case "scope": fixture.Document["scope"] = "other"; break;
            case "format": fixture.Document["format_version"] = 2; break;
            case "anchor": fixture.Document["anchor_utc"] = Fixture.Anchor.AddDays(1); break;
            case "anchor-offset": fixture.Document["anchor_utc"] = Fixture.Anchor.ToOffset(TimeSpan.FromHours(9)); break;
            case "missing-state": fixture.States.RemoveAt(11); break;
            case "duplicate-epoch": fixture.States[1]!["epoch"] = 0; break;
            case "invalid-epoch": fixture.States[11]!["epoch"] = 12; break;
            case "duplicate-table": fixture.Packages(0)[1] = fixture.Package(0).DeepClone(); break;
            case "extra-table": fixture.Packages(0).Add(fixture.Package(0).DeepClone()); break;
            case "duplicate-remote": fixture.Packages(0)[1]!["remote_path"] = fixture.Package(0)["remote_path"]!.DeepClone(); break;
        }
        fixture.Save();
        Assert.Throws<InvalidDataException>(() => fixture.Load());
    }

    [Fact]
    public void RejectsManifestDigestMismatch()
    {
        using var fixture = new Fixture();
        Assert.Throws<InvalidDataException>(() => TotalWarCalendarRelease.Load(fixture.Manifest, new string('0', 64), Fixture.Anchor));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsChangedFileHashOrSize(bool changeSize)
    {
        using var fixture = new Fixture();
        var package = fixture.Package(11);
        var path = Path.Combine(fixture.Root, package["storage_path"]!.GetValue<string>());
        File.WriteAllBytes(path, changeSize ? [9] : [9, 9, 9]);
        var error = Assert.Throws<InvalidDataException>(() => fixture.Load());
        Assert.Contains(changeSize ? "size mismatch" : "file digest mismatch", error.Message);
    }

    [Theory]
    [InlineData("../outside.pack")]
    [InlineData("/outside.pack")]
    [InlineData("/example/invalid-path")]
    [InlineData("packs/../outside.pack")]
    [InlineData("packs\\outside.pack")]
    public void RejectsStoragePathEscape(string path)
    {
        using var fixture = new Fixture();
        fixture.Package(0)["storage_path"] = path;
        fixture.Save();
        Assert.Contains("storage path", Assert.Throws<InvalidDataException>(() => fixture.Load()).Message);
    }

    [Theory]
    [InlineData("10000")]
    [InlineData("9999")]
    public void RejectsTableVersionThatDoesNotIncrease(string version)
    {
        using var fixture = new Fixture();
        fixture.Package(1)["package_version"] = version;
        fixture.Package(1)["remote_path"] = $"Master/events_{version}.pack";
        fixture.Save();
        Assert.Contains("increase", Assert.Throws<InvalidDataException>(() => fixture.Load()).Message);
    }

    [Theory]
    [InlineData("file_path", "Other")]
    [InlineData("package_type", "2")]
    [InlineData("package_id", "99")]
    public void RejectsIdentityChangeBetweenStates(string property, string value)
    {
        using var fixture = new Fixture();
        fixture.Package(1)[property] = value;
        if (property == "file_path") fixture.Package(1)["remote_path"] = $"{value}/events_10001.pack";
        fixture.Save();
        Assert.Contains("identity changed", Assert.Throws<InvalidDataException>(() => fixture.Load()).Message);
    }

    [Theory]
    [InlineData("17", 0, "1700")]
    [InlineData("17", 11, "1711")]
    [InlineData("2147483647", 11, "214748364711")]
    public void ResourceVersionIncludesCalendarEpoch(string baseVersion, int epoch, string expected) =>
        Assert.Equal(expected, TotalWarCalendarRelease.EffectiveResourceVersion(baseVersion, epoch));

    [Theory]
    [InlineData(-1)]
    [InlineData(12)]
    public void RejectsOutOfRangeEpoch(int epoch)
    {
        using var fixture = new Fixture();
        Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Load().GetPackages(epoch));
        Assert.Throws<ArgumentOutOfRangeException>(() => TotalWarCalendarRelease.EffectiveResourceVersion("1", epoch));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData(" 1")]
    [InlineData("+1")]
    public void RejectsNonPositiveOrNonNumericResourceVersion(string value) =>
        Assert.Throws<ArgumentException>(() => TotalWarCalendarRelease.EffectiveResourceVersion(value, 0));

    [Fact]
    public void ResourceVersionArithmeticIsChecked() =>
        Assert.Throws<OverflowException>(() => TotalWarCalendarRelease.EffectiveResourceVersion(long.MaxValue.ToString(), 11));

    private sealed class Fixture : IDisposable
    {
        internal static readonly DateTimeOffset Anchor = new(2026, 10, 8, 0, 0, 0, TimeSpan.Zero);
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "lf-totalwar-calendar-" + Guid.NewGuid().ToString("N"));
        public string Manifest => Path.Combine(Root, "resource-manifest.json");
        public JsonObject Document { get; }
        public JsonArray States => Document["states"]!.AsArray();
        private string digest = "";

        public Fixture()
        {
            Directory.CreateDirectory(Root);
            Document = new JsonObject { ["scope"] = "totalwar-monthly-calendar/v1", ["format_version"] = 1,
                ["anchor_utc"] = Anchor, ["states"] = new JsonArray() };
            for (var epoch = 0; epoch < 12; epoch++)
            {
                var packages = new JsonArray();
                foreach (var name in new[] { "events", "event_groups", "totalwars" })
                {
                    byte[] raw = [(byte)epoch, 2, 3];
                    var storage = $"packs/{epoch}/{name}.pack";
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Root, storage))!);
                    File.WriteAllBytes(Path.Combine(Root, storage), raw);
                    packages.Add(JsonSerializer.SerializeToNode(new ResourcePackage { FileName = name,
                        PackageVersion = (10000 + epoch).ToString(), FilePath = "Master", PackageType = "1", PackageId = "0",
                        RemotePath = $"Master/{name}_{10000 + epoch}.pack", StoragePath = storage, FileSize = raw.Length,
                        FileHash = Convert.ToHexString(SHA512.HashData(raw)).ToLowerInvariant() }));
                }
                States.Add(new JsonObject { ["epoch"] = epoch, ["resources"] = packages });
            }
            Save();
        }

        public void EnableMissionWindows()
        {
            Document["include_shop_categories"] = true;
            Document["include_mission_windows"] = true;
            var boundaries = new List<DateTimeOffset> { Anchor, Anchor.AddDays(3).AddTicks(1) };
            for (var month = 1; month <= 5; month++)
            {
                boundaries.Add(Anchor.AddMonths(month));
                boundaries.Add(Anchor.AddMonths(month).AddDays(7));
            }
            Document["boundaries_utc"] = JsonSerializer.SerializeToNode(boundaries.Order().ToArray());
            for (var epoch = 0; epoch < 12; epoch++)
            foreach (var name in new[] { "shop_categories", "missions", "mission_groups" })
            {
                var package = Package(epoch).DeepClone().AsObject();
                package["file_name"] = name;
                package["remote_path"] = $"Master/{name}_{10000 + epoch}.pack";
                Packages(epoch).Add(package);
            }
            States.Insert(2, States[1]!.DeepClone());
            for (var epoch = 0; epoch < States.Count; epoch++) States[epoch]!["epoch"] = epoch;
            Document["source_packages"] = Packages(0).DeepClone();
            Save();
        }

        public void EnableEventWindows(bool includeGacha, bool includeDrops, int stride = 100,
            int stateCount = 13, int eventCount = 1)
        {
            EnableMissionWindows();
            Document["include_event_windows"] = true;
            Document["include_gacha_tables"] = includeGacha;
            Document["include_drop_previews"] = includeDrops;
            Document["resource_version_stride"] = stride;
            var names = new List<string> { "banners", "stages", "chapters", "episodes", "event_effectivenesses" };
            if (includeDrops) names.Add("drop_boxes");
            if (includeGacha) names.AddRange(["gachas", "gacha_buttons", "gacha_box_groups", "gacha_boxes", "gacha_prizes"]);
            var template = Packages(0).DeepClone().AsArray();
            foreach (var name in names)
            {
                var package = template[0]!.DeepClone().AsObject();
                package["file_name"] = name;
                template.Add(package);
            }
            foreach (var package in template.OfType<JsonObject>())
            {
                var raw = System.Text.Encoding.UTF8.GetBytes(package["file_name"]!.ToString());
                var storage = $"packs/{package["file_name"]}.pack";
                File.WriteAllBytes(Path.Combine(Root, storage), raw);
                package["storage_path"] = storage;
                package["file_size"] = raw.Length;
                package["file_hash"] = Convert.ToHexString(SHA512.HashData(raw)).ToLowerInvariant();
                package["archive_member"] = $"fixture/files/dl/{storage}";
            }
            var boundaries = new SortedSet<DateTimeOffset>(
                Document["boundaries_utc"]!.Deserialize<DateTimeOffset[]>()!);
            for (var tick = 1; boundaries.Count < stateCount - 1; tick++) boundaries.Add(Anchor.AddTicks(tick));
            Document["boundaries_utc"] = JsonSerializer.SerializeToNode(boundaries.ToArray());
            var windows = new JsonArray();
            for (var index = 0; index < eventCount; index++)
                windows.Add(new JsonObject { ["event_group_id"] = index + 1, ["starts_at_utc"] = Anchor,
                    ["ends_at_utc"] = Anchor.AddMonths(1), ["exchange_ends_at_utc"] = Anchor.AddMonths(1).AddDays(7) });
            Document["event_windows"] = windows;
            States.Clear();
            for (var epoch = 0; epoch < stateCount; epoch++)
            {
                var packages = template.DeepClone().AsArray();
                foreach (var package in packages.OfType<JsonObject>())
                {
                    package["package_version"] = (10000 + epoch).ToString();
                    package["remote_path"] = $"Master/{package["file_name"]}_{10000 + epoch}.pack";
                }
                States.Add(new JsonObject { ["epoch"] = epoch, ["resources"] = packages });
            }
            Document["source_packages"] = Packages(0).DeepClone();
            Save();
        }

        public JsonArray Packages(int epoch) => States[epoch]!["resources"]!.AsArray();
        public void EnableRaidWindows(DateTimeOffset? firstEnd = null)
        {
            EnableEventWindows(false, false);
            Document["include_raid_windows"] = true;
            Document["resource_version_stride"] = 1000;
            var anchor = Anchor.AddMonths(1);
            Document["raid_anchor_utc"] = anchor;
            if (firstEnd.HasValue) Document["raid_first_battle_end_utc"] = firstEnd.Value;
            Document["raid_fallback_origin"] = DateTimeOffset.Parse("2024-01-01T00:00:00+09:00");
            var options = new GameplayPublicationOptions { RaidSequenceStartAtUtc = anchor, RaidFirstBattleEndAtUtc = firstEnd };
            var boundaries = new SortedSet<DateTimeOffset>(Document["boundaries_utc"]!.Deserialize<DateTimeOffset[]>()!);
            var windows = new JsonArray();
            foreach (var id in Enumerable.Range(1, 17))
            {
                var window = RaidCalendar.Window(options, id);
                boundaries.UnionWith([window.Start, window.BattleEnd, window.ExchangeEnd]);
                windows.Add(new JsonObject { ["raid_id"] = id, ["event_group_id"] = window.EventGroupId,
                    ["starts_at_utc"] = window.Start, ["ends_at_utc"] = window.BattleEnd,
                    ["exchange_ends_at_utc"] = window.ExchangeEnd });
            }
            Document["raid_windows"] = windows;
            Document["boundaries_utc"] = JsonSerializer.SerializeToNode(boundaries.ToArray());
            var template = Packages(0).DeepClone().AsArray();
            foreach (var name in new[] { "raids", "items" })
            {
                var package = template[0]!.DeepClone().AsObject();
                package["file_name"] = name;
                package["remote_path"] = $"Master/{name}_10000.pack";
                var storage = $"packs/{name}.pack";
                var raw = System.Text.Encoding.UTF8.GetBytes(name);
                File.WriteAllBytes(Path.Combine(Root, storage), raw);
                package["storage_path"] = storage;
                package["file_size"] = raw.Length;
                package["file_hash"] = Convert.ToHexString(SHA512.HashData(raw)).ToLowerInvariant();
                package["archive_member"] = $"fixture/files/dl/{storage}";
                template.Add(package);
            }
            States.Clear();
            for (var epoch = 0; epoch <= boundaries.Count; epoch++)
                States.Add(new JsonObject { ["epoch"] = epoch, ["resources"] = template.DeepClone() });
            Document["source_packages"] = template.DeepClone();
            Save();
        }
        public TotalWarCalendarRelease LoadWithRaidSources(IReadOnlyList<ResourcePackage> sources,
            DateTimeOffset anchor, DateTimeOffset origin, DateTimeOffset? firstEnd = null) =>
            TotalWarCalendarRelease.Load(Manifest, digest, Anchor, sources, anchor, origin, firstEnd);
        public ResourceCatalog CreateCatalog(TimeProvider clock, IHttpContextAccessor accessor,
            GameplayPublicationOptions? gameplay = null, LostFlagOptions? lostFlag = null)
        {
            var snapshot = Path.Combine(Root, "snapshot.json");
            File.WriteAllText(snapshot, new JsonObject
            {
                ["format_version"] = 1, ["archive_sha256"] = new string('a', 64),
                ["counts"] = new JsonObject
                {
                    ["manifest_entries"] = Packages(0).Count, ["archive_pack_entries"] = Packages(0).Count,
                    ["verified_packages"] = Packages(0).Count, ["missing_packages"] = 0, ["unmatched_packages"] = 0
                },
                ["packages"] = Packages(0).DeepClone()
            }.ToJsonString());
            var catalog = new ResourceCatalog(new TestHostEnvironment { ContentRootPath = Root },
                Options.Create(new ResourceCatalogOptions
                {
                    ContentRoot = Root, SnapshotPath = snapshot, RequireSnapshot = true, VerifyContentHashes = true,
                    TotalWarCalendarManifestPath = Manifest, TotalWarCalendarManifestSha256 = digest
                }), NullLogger<ResourceCatalog>.Instance,
                Options.Create(gameplay ?? new GameplayPublicationOptions
                {
                    EnforceWindow = true, EnableTotalWarMonthlyCalendar = true, StartsAtUtc = Anchor
                }), clock, accessor, Options.Create(lostFlag ?? new LostFlagOptions()));
            catalog.Initialize();
            return catalog;
        }
        public JsonObject Package(int epoch) => Packages(epoch)[0]!.AsObject();
        public JsonArray AddRetained(int epochs)
        {
            var retained = new JsonArray();
            for (var epoch = 0; epoch < epochs; epoch++)
            foreach (var original in Packages(epoch).OfType<JsonObject>())
            {
                var item = original.DeepClone().AsObject();
                var name = item["file_name"]!.ToString();
                var version = (9000 + epoch).ToString();
                var storage = $"retained/{name}_{version}.pack";
                Directory.CreateDirectory(Path.Combine(Root, "retained"));
                byte[] raw = [7, 8, 9];
                File.WriteAllBytes(Path.Combine(Root, storage), raw);
                item["package_version"] = version;
                item["remote_path"] = $"Master/{name}_{version}.pack";
                item["storage_path"] = storage;
                item["file_size"] = raw.Length;
                item["file_hash"] = Convert.ToHexString(SHA512.HashData(raw)).ToLowerInvariant();
                retained.Add(item);
            }
            Document["retained_resources"] = retained;
            Save();
            return retained;
        }
        public TotalWarCalendarRelease Load() => TotalWarCalendarRelease.Load(Manifest, digest, Anchor);
        public TotalWarCalendarRelease LoadWithSources(IReadOnlyList<ResourcePackage> sources) =>
            TotalWarCalendarRelease.Load(Manifest, digest, Anchor, sources);
        public void Save()
        {
            File.WriteAllText(Manifest, Document.ToJsonString());
            digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Manifest))).ToLowerInvariant();
        }
        public void Dispose() => Directory.Delete(Root, true);
    }

    private sealed class MutableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
