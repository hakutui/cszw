using System.Text.Json;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RemainingActivityInventoryTests
{
    [Fact]
    public void RemainingOrdinaryActivitiesHaveStageAndScheduleInventory()
    {
        var path = FindContentFile("remaining-event-inventory-740.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var rows = document.RootElement.EnumerateArray().ToArray();

        Assert.Equal(42, rows.Length);
        Assert.Equal(487, rows.Sum(row => row.GetProperty("stage_count").GetInt32()));
        Assert.Equal(
            new[] { 15, 17, 19, 21, 23, 25, 27, 29, 31, 33, 35, 37, 39, 41, 43, 45, 47,
                49, 51, 53, 55, 57, 59, 61, 63, 65, 69, 71, 72, 75, 77, 78, 80,
                81, 83, 84, 85, 87, 88, 91, 92, 93 },
            rows.Select(row => row.GetProperty("event_group_id").GetInt32()));
        Assert.All(rows, row =>
        {
            Assert.True(row.GetProperty("stage_count").GetInt32() > 0);
            Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("name").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("starts_at").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("ends_at").GetString()));
        });
    }

    [Fact]
    public void RemainingOrdinaryActivitiesHaveOfflineWikiEvidenceBindings()
    {
        var path = FindContentFile("followup-wiki-evidence-740.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var groups = document.RootElement.GetProperty("groups").EnumerateArray().ToArray();

        Assert.Equal(48, groups.Length);
        Assert.All(groups, group =>
        {
            Assert.True(group.GetProperty("event_group_id").GetInt32() >= 7);
            Assert.False(string.IsNullOrWhiteSpace(group.GetProperty("wiki_page_id").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(group.GetProperty("wiki_source_path").GetString()));
            Assert.Equal("wiki-offline-raw; master-join-required",
                group.GetProperty("evidence_state").GetString());
        });
    }

    [Fact]
    public void FollowupMissionRecoveryKeepsUnsupportedRowsExplicit()
    {
        var path = FindContentFile("followup-mission-recovery-report-740.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(48, document.RootElement.GetProperty("groups").GetArrayLength());
        Assert.Equal(2975, document.RootElement.GetProperty("source_rows").GetInt32());
        Assert.Equal(2001, document.RootElement.GetProperty("recovered_rows").GetInt32());
        Assert.Contains(document.RootElement.GetProperty("groups").EnumerateArray(),
            group => group.GetInt32() == 93);
        var finalGroup = document.RootElement.GetProperty("stats").GetProperty("93");
        Assert.Equal(29, finalGroup.GetProperty("source_rows").GetInt32());
        Assert.Equal(29, finalGroup.GetProperty("recovered_rows").GetInt32());
        Assert.Equal(0, finalGroup.GetProperty("unresolved_rows").GetInt32());
        Assert.Equal(0, document.RootElement.GetProperty("unresolved_rows").GetInt32());
        Assert.Equal(794, document.RootElement.GetProperty("covered_specialized_rows").GetInt32());
        Assert.Equal(180, document.RootElement.GetProperty("classified_nonordinary_rows").GetInt32());
        Assert.Equal(40, document.RootElement.GetProperty("stage_missions_rows").GetInt32());
        Assert.Empty(document.RootElement.GetProperty("unresolved").EnumerateArray());
        Assert.All(document.RootElement.GetProperty("classified").EnumerateArray(), row =>
            Assert.False(row.GetProperty("obligation").GetBoolean()));

        var loginPath = FindContentFile("followup-login-evidence-740.json");
        using var login = JsonDocument.Parse(File.ReadAllText(loginPath));
        Assert.Equal("wiki-resolved-common-assets; remaining-unresolved",
            login.RootElement.GetProperty("catalog_state").GetString());
        Assert.True(login.RootElement.GetProperty("groups").GetArrayLength() >= 41);
        Assert.Equal("master-exact-event-login-bonuses", login.RootElement
            .GetProperty("master_source").GetProperty("catalog_state").GetString());
        Assert.Equal(96, login.RootElement.GetProperty("master_bonuses").GetArrayLength());
        Assert.Contains(login.RootElement.GetProperty("groups").EnumerateArray(), group =>
            group.GetProperty("entries").EnumerateArray().Any(entry =>
                entry.GetProperty("executable").GetBoolean()));
    }

    private static string FindContentFile(string fileName)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "src", "LostFlag.Server", "Content", fileName);
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException(fileName);
    }
}
