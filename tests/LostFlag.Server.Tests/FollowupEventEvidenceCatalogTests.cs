using System.Text.Json;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FollowupEventEvidenceCatalogTests
{
    [Fact]
    public void FollowupEvidenceContainsOnlyTheRequestedOrdinaryActivities()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(FindCatalogPath()));
        var root = document.RootElement;

        Assert.Equal("lostflag-followup-event-evidence/v1", root.GetProperty("schema_version").GetString());
        Assert.Equal("unpublished_client_master_evidence", root.GetProperty("catalog_state").GetString());
        Assert.Equal(
            new[] { 7, 9, 11, 13, 14 },
            root.GetProperty("groups").EnumerateArray()
                .Select(group => group.GetProperty("event_group_id").GetInt32()));
        Assert.Equal(90, root.GetProperty("counts").GetProperty("stage_count").GetInt32());
        Assert.Equal(107, root.GetProperty("counts").GetProperty("episode_count").GetInt32());
        Assert.Equal(23, root.GetProperty("counts").GetProperty("exhibition_count").GetInt32());

        var expected = new Dictionary<int, (int Stages, int Episodes, int Exhibitions)>
        {
            [7] = (34, 40, 10),
            [9] = (16, 21, 4),
            [11] = (16, 18, 5),
            [13] = (8, 6, 0),
            [14] = (16, 22, 4)
        };
        foreach (var group in root.GetProperty("groups").EnumerateArray())
        {
            var id = group.GetProperty("event_group_id").GetInt32();
            var counts = expected[id];
            Assert.Equal(counts.Stages, group.GetProperty("stage_count").GetInt32());
            Assert.Equal(counts.Episodes, group.GetProperty("episode_count").GetInt32());
            Assert.Equal(counts.Exhibitions, group.GetProperty("exhibition_count").GetInt32());
            Assert.NotEmpty(group.GetProperty("stage_rows").EnumerateArray());
            Assert.NotEmpty(group.GetProperty("episode_rows").EnumerateArray());
        }

        Assert.Contains(
            root.GetProperty("unresolved").EnumerateArray(),
            value => value.GetString()!.Contains("not guessed", StringComparison.Ordinal));
    }

    private static string FindCatalogPath()
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                var candidate = Path.Combine(
                    directory.FullName,
                    "src",
                    "LostFlag.Server",
                    "Content",
                    "followup-event-evidence-740.json");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        throw new FileNotFoundException("Follow-up activity evidence catalog was not found.");
    }
}
