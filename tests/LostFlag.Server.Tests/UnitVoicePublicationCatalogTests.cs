using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UnitVoicePublicationCatalogTests
{
    [Fact]
    public void EveryPublishedUnitUsesNativeContractAndAwakeningVoiceThresholds()
    {
        var catalog = UnitVoicePublicationCatalog.LoadFromContentRoot(ServerContentRoot,
            AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot));
        foreach (var publication in catalog.Publications)
        foreach (var promotion in new[] {0,1,6,7,8,9,10,15})
        foreach (var rank in new[] {1,4,5})
        {
            var unit = new PlayerUnitRecord(publication.UnitId,DateTimeOffset.UnixEpoch,1,0,promotion,rank,0,false,0,0);
            // Native message IDs have three exceptional numbering schemes.
            var suffixes = unit.UnitId switch { 201 => new[] {4,6,7,8,9}, 8301 => new[] {19,20,21,22,23}, _ => new[] {4,5,6,7,8} };
            var messagePrefix = (unit.UnitId == 3807 ? 38007 : unit.UnitId)*1000;
            var expected = publication.Messages.Select(m=>m.MessageId).ToList();
            if (promotion>=1) expected.Add(messagePrefix+suffixes[0]);
            if (promotion>=7) expected.Add(messagePrefix+suffixes[1]);
            if (rank>=5) expected.Add(messagePrefix+suffixes[2]);
            if (promotion>=9) expected.Add(messagePrefix+suffixes[3]);
            if (promotion>=10) expected.Add(messagePrefix+suffixes[4]);
            Assert.Equal(expected.Order(),catalog.GetUnlockedMessageIds(unit));
            Assert.Empty(UnitVoicePublicationCatalog.Empty.GetUnlockedMessageIds(unit));
        }
    }

    [Fact]
    public void LoadExposesAllApprovedUnconditionalMessagesForResourceClosedUnits()
    {
        var unitCatalog = AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot);
        var catalog = UnitVoicePublicationCatalog.LoadFromContentRoot(
            ServerContentRoot,
            unitCatalog);

        Assert.Equal(
            UnitVoicePublicationCatalog.ExpectedPublishedUnitCount,
            catalog.Publications.Count);
        Assert.Equal(
            UnitVoicePublicationCatalog.ExpectedPublishedMessageCount,
            catalog.Publications.Sum(publication => publication.Messages.Count));
        Assert.Equal(
            unitCatalog.Units.Select(unit => unit.UnitId).Order(),
            catalog.Publications.Select(publication => publication.UnitId).Order());

        var publication = Assert.Single(
            catalog.Publications,
            entry => entry.UnitId == 801);
        Assert.Equal(
            "Android/Sound/Voice/0000801/Sound_Voice_0000801_47200.pack",
            publication.RequiredVoicePackage);
        Assert.Equal(
            new[] { 801001, 801002, 801003 },
            publication.Messages.Select(message => message.MessageId));
        Assert.All(
            publication.Messages,
            message =>
            {
                Assert.Equal(801, message.UnitId);
                Assert.Equal(1, message.MessageType);
                Assert.Equal(0, message.IsNotPlay);
                Assert.Equal(0, message.UnlockConditionType);
                Assert.Equal(0, message.UnlockConditionId);
                Assert.Equal(2, message.SoundPaths.Count);
                Assert.Equal(2, message.TranslationTargets.Count);
                Assert.Equal(2, message.MessageFields!.Count);
                Assert.Empty(message.SourceSafeFields!);
            });
        Assert.True(catalog.TryGetPublishedMessageIds(801, out var messageIds));
        Assert.Equal(new[] { 801001, 801002, 801003 }, messageIds);
        Assert.True(catalog.TryGetPublishedMessageIds(201, out var starterMessageIds));
        Assert.Equal(new[] { 201001, 201002, 201003 }, starterMessageIds);
        Assert.False(catalog.TryGetPublishedMessageIds(999, out _));

        Assert.Equal(
            UnitVoicePublicationCatalog.ExpectedTranslatedFieldCount,
            catalog.Publications.Sum(publicationEntry =>
                publicationEntry.Messages.Sum(message => message.TranslationTargets.Count)));
        Assert.Equal(
            UnitVoicePublicationCatalog.ExpectedSourceSafeFieldCount,
            catalog.Publications.Sum(publicationEntry =>
                publicationEntry.Messages.Sum(message => message.SourceSafeFields!.Count)));
        Assert.Equal(
            new[] { 4301003, 20101003 },
            catalog.Publications
                .SelectMany(publicationEntry => publicationEntry.Messages)
                .Where(message => message.SourceSafeFields!.Count > 0)
                .Select(message => message.MessageId)
                .Order());
    }

    [Fact]
    public void LoadRejectsUnapprovedMessageMetadata()
    {
        var root = LoadCanonicalJson();
        root["published_units"]!.AsArray()[0]!["messages"]!.AsArray()[0]!["message_type"] = 2;

        using var fixture = new CatalogFixture(root);
        var unitCatalog = AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot);

        var exception = Assert.Throws<InvalidOperationException>(
            () => UnitVoicePublicationCatalog.Load(fixture.Path, unitCatalog));

        Assert.Contains("message metadata", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRejectsMismatchedVoiceResourcePackage()
    {
        var root = LoadCanonicalJson();
        root["published_units"]!.AsArray()[0]!["required_voice_package"] =
            "Android/Sound/Voice/0000801/Sound_Voice_0000801_00000.pack";

        using var fixture = new CatalogFixture(root);
        var unitCatalog = AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot);

        var exception = Assert.Throws<InvalidOperationException>(
            () => UnitVoicePublicationCatalog.Load(fixture.Path, unitCatalog));

        Assert.Contains("resource scope", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRejectsAnUnapprovedTranslationOrMasterRevision()
    {
        var root = LoadCanonicalJson();
        root["source_revision"]!["translation_revision"] = "translation-invalid";

        using var fixture = new CatalogFixture(root);
        var unitCatalog = AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot);

        var exception = Assert.Throws<InvalidOperationException>(
            () => UnitVoicePublicationCatalog.Load(fixture.Path, unitCatalog));

        Assert.Contains("source revision", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeLoadDoesNotLetRejectedMessageCollisionHideLaterValidUnit()
    {
        var root = LoadCanonicalJson();
        var publishedUnits = root["published_units"]!.AsArray();
        var unit201Index = publishedUnits
            .Select((node, index) => (Node: node!.AsObject(), Index: index))
            .Single(entry => entry.Node["unit_id"]!.GetValue<int>() == 201)
            .Index;
        var collidingUnit201 = publishedUnits[unit201Index]!.DeepClone().AsObject();
        var collidingMessage = collidingUnit201["messages"]!.AsArray()[0]!.AsObject();
        collidingMessage["message_id"] = 101001;
        var translationTargets = collidingMessage["translation_targets"]!.AsArray();
        for (var index = 0; index < translationTargets.Count; index++)
        {
            var target = translationTargets[index]!.GetValue<string>();
            translationTargets[index] = target.Replace(
                "Master/unit_messages#201001:",
                "Master/unit_messages#101001:",
                StringComparison.Ordinal);
        }
        publishedUnits.Insert(unit201Index, collidingUnit201);

        using var fixture = new CatalogFixture(root);
        var unitCatalog = AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot);

        var catalog = UnitVoicePublicationCatalog.LoadAvailableFromContentRoot(
            fixture.ContentRoot,
            unitCatalog,
            _ => true);

        Assert.True(catalog.TryGetPublishedMessageIds(201, out var messageIds));
        Assert.Equal(new[] { 201001, 201002, 201003 }, messageIds);
    }

    private static string ServerContentRoot => Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static JsonObject LoadCanonicalJson() =>
        JsonNode.Parse(File.ReadAllText(
            Path.Combine(ServerContentRoot, "Content", UnitVoicePublicationCatalog.FileName)))!.AsObject();

    private static string FindProjectRoot([System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "")
    {
        foreach (var startingDirectory in new[]
                 {
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory(),
                     Path.GetDirectoryName(sourceFile)!
                 })
        {
            for (var directory = new DirectoryInfo(startingDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(
                        directory.FullName,
                        "src",
                        "LostFlag.Server",
                        "LostFlag.Server.csproj")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate the Lost Flag project root.");
    }

    private sealed class CatalogFixture : IDisposable
    {
        private readonly string root;

        public CatalogFixture(JsonObject document)
        {
            root = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "lost-flag-unit-voice-publication-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(System.IO.Path.Combine(root, "Content"));
            Path = System.IO.Path.Combine(
                root,
                "Content",
                UnitVoicePublicationCatalog.FileName);
            File.WriteAllText(Path, document.ToJsonString());
        }

        public string ContentRoot => root;

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
