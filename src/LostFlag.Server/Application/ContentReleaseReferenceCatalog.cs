using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Explicit mainline publication slice backed by the immutable 7.4.0 stage ledger.
/// The source ledger contains more stages, but the current revision authorizes only
/// the evidence-closed subset through Q21 and binds its native Unity Master closure.
/// Stages with incomplete resources remain unpublished.
/// </summary>
public static class MainlineReleaseCatalog
{
    public const string UnpublishedRevision = "mainline-unpublished/v1";
    public static readonly string Q101Q102Revision =
        $"lostflag-mainline-bundle/v1;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId},{QuestOptions.SecondNormalStageId}";
    public static readonly string Q101Q102Q103Revision =
        $"lostflag-mainline-bundle/v2;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId},{QuestOptions.SecondNormalStageId}," +
        $"{QuestOptions.ThirdNormalStageId}";
    public static readonly string Q101Q102Q103Q104Revision =
        $"lostflag-mainline-bundle/v3;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId},{QuestOptions.SecondNormalStageId}," +
        $"{QuestOptions.ThirdNormalStageId},{QuestOptions.FourthNormalStageId}";
    public static readonly string Q101Q102Q103Q104Q105Revision =
        $"lostflag-mainline-bundle/v4;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId},{QuestOptions.SecondNormalStageId}," +
        $"{QuestOptions.ThirdNormalStageId},{QuestOptions.FourthNormalStageId}," +
        $"{QuestOptions.FifthNormalStageId}";
    public static readonly string Q101Q102Q103Q104Q105Q106Revision =
        $"lostflag-mainline-bundle/v5;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId},{QuestOptions.SecondNormalStageId}," +
        $"{QuestOptions.ThirdNormalStageId},{QuestOptions.FourthNormalStageId}," +
        $"{QuestOptions.FifthNormalStageId},{QuestOptions.SixthNormalStageId}";
    public static readonly string Q101Q102Q103Q104Q105Q106Q107Revision =
        $"lostflag-mainline-bundle/v6;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId},{QuestOptions.SecondNormalStageId}," +
        $"{QuestOptions.ThirdNormalStageId},{QuestOptions.FourthNormalStageId}," +
        $"{QuestOptions.FifthNormalStageId},{QuestOptions.SixthNormalStageId}," +
        $"{QuestOptions.SeventhNormalStageId}";
    public static readonly string Q101Q102Q103Q104Q105Q106Q107Q108Revision =
        $"lostflag-mainline-bundle/v7;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId},{QuestOptions.SecondNormalStageId}," +
        $"{QuestOptions.ThirdNormalStageId},{QuestOptions.FourthNormalStageId}," +
        $"{QuestOptions.FifthNormalStageId},{QuestOptions.SixthNormalStageId}," +
        $"{QuestOptions.SeventhNormalStageId},{QuestOptions.EighthNormalStageId}";
    public static readonly string Q101ThroughQ201Revision =
        $"lostflag-mainline-bundle/v8;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId},{QuestOptions.SecondNormalStageId}," +
        $"{QuestOptions.ThirdNormalStageId},{QuestOptions.FourthNormalStageId}," +
        $"{QuestOptions.FifthNormalStageId},{QuestOptions.SixthNormalStageId}," +
        $"{QuestOptions.SeventhNormalStageId},{QuestOptions.EighthNormalStageId}," +
        $"{QuestOptions.NinthNormalStageId}";
    public static readonly string Q101ThroughQ202Revision =
        $"lostflag-mainline-bundle/v9;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId}-{QuestOptions.EighthNormalStageId}," +
        $"{QuestOptions.NinthNormalStageId},{QuestOptions.TenthNormalStageId}";
    public static readonly string Q101ThroughQ203Revision =
        $"lostflag-mainline-bundle/v10;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId}-{QuestOptions.EighthNormalStageId}," +
        $"{QuestOptions.NinthNormalStageId}-{QuestOptions.EleventhNormalStageId}";
    public static readonly string Q101ThroughQ205Revision =
        $"lostflag-mainline-bundle/v11;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId}-{QuestOptions.EighthNormalStageId}," +
        $"{QuestOptions.NinthNormalStageId}-{QuestOptions.EleventhNormalStageId}," +
        $"{QuestOptions.Q205NormalStageId}";
    public static readonly string Q101ThroughQ206Revision =
        $"lostflag-mainline-bundle/v12;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId}-{QuestOptions.EighthNormalStageId}," +
        $"{QuestOptions.NinthNormalStageId}-{QuestOptions.EleventhNormalStageId}," +
        $"{QuestOptions.Q205NormalStageId},{QuestOptions.Q206NormalStageId}";
    public static readonly string Q101ThroughQ207Revision =
        $"lostflag-mainline-bundle/v13;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId}-{QuestOptions.EighthNormalStageId}," +
        $"{QuestOptions.NinthNormalStageId}-{QuestOptions.EleventhNormalStageId}," +
        $"{QuestOptions.Q205NormalStageId},{QuestOptions.Q206NormalStageId}," +
        $"{QuestOptions.Q207NormalStageId}";
    public static readonly string Q101ThroughQ208Revision =
        $"lostflag-mainline-bundle/v14;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId}-{QuestOptions.EighthNormalStageId}," +
        $"{QuestOptions.NinthNormalStageId}-{QuestOptions.EleventhNormalStageId}," +
        $"{QuestOptions.Q205NormalStageId},{QuestOptions.Q206NormalStageId}," +
        $"{QuestOptions.Q207NormalStageId},{QuestOptions.Q208NormalStageId}";
    public static readonly string Q101ThroughQ301Revision =
        $"lostflag-mainline-bundle/v15;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId}-{QuestOptions.EighthNormalStageId}," +
        $"{QuestOptions.NinthNormalStageId}-{QuestOptions.EleventhNormalStageId}," +
        $"{QuestOptions.Q205NormalStageId},{QuestOptions.Q206NormalStageId}," +
        $"{QuestOptions.Q207NormalStageId},{QuestOptions.Q208NormalStageId}," +
        $"{QuestOptions.Q301NormalStageId}";
    public static readonly string Q101ThroughQ302Revision =
        $"lostflag-mainline-bundle/v16;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId}-{QuestOptions.EighthNormalStageId}," +
        $"{QuestOptions.NinthNormalStageId}-{QuestOptions.EleventhNormalStageId}," +
        $"{QuestOptions.Q205NormalStageId},{QuestOptions.Q206NormalStageId}," +
        $"{QuestOptions.Q207NormalStageId},{QuestOptions.Q208NormalStageId}," +
        $"{QuestOptions.Q301NormalStageId},{QuestOptions.Q302NormalStageId}";
    public static readonly string LedgerBatchOneRevision =
        $"lostflag-mainline-bundle/v17;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"stages={QuestOptions.FirstNormalStageId}-{QuestOptions.EighthNormalStageId}," +
        $"{QuestOptions.NinthNormalStageId}-{QuestOptions.EleventhNormalStageId}," +
        $"{QuestOptions.Q205NormalStageId},{QuestOptions.Q206NormalStageId}," +
        $"{QuestOptions.Q207NormalStageId},{QuestOptions.Q208NormalStageId}," +
        $"{QuestOptions.Q301NormalStageId},{QuestOptions.Q302NormalStageId}," +
        "110110304-110110306,110110308-110110309";
    public static readonly string Q310AndLedgerBatchTwoRevision =
        $"lostflag-mainline-bundle/v18;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "prefix=110110;" +
        "stages=101-108,201-203,205-208,301-302,304-306,308-310," +
        "401-402,404-406,408-409";
    public static readonly string Q410AndQ5OrdinaryRevision =
        $"lostflag-mainline-bundle/v19;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "prefix=110110;" +
        "stages=101-108,201-203,205-208,301-302,304-306,308-310," +
        "401-402,404-406,408-410,501,504-506,508-509";
    public static readonly string Q5BossBatchRevision =
        $"lostflag-mainline-bundle/v20;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "prefix=110110;" +
        "stages=101-108,201-203,205-208,301-302,304-306,308-310," +
        "401-402,404-406,408-410,501,503-510";
    public static readonly string Q303BossRevision =
        $"lostflag-mainline-bundle/v21;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "prefix=110110;" +
        "stages=101-108,201-203,205-208,301-306,308-310," +
        "401-402,404-406,408-410,501,503-510";
    public static readonly string Q6BatchRevision =
        $"lostflag-mainline-bundle/v22;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "prefix=110110;" +
        "stages=101-108,201-203,205-208,301-306,308-310," +
        "401-402,404-406,408-410,501,503-510,601-610";
    public static readonly string Q502CorrectionRevision =
        $"lostflag-mainline-bundle/v23;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "prefix=110110;" +
        "stages=101-108,201-203,205-208,301-306,308-310," +
        "401-402,404-406,408-410,501-510,601-610";
    public static readonly string Q7BatchRevision =
        $"lostflag-mainline-bundle/v24;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "prefix=110110;" +
        "stages=101-108,201-203,205-208,301-306,308-310," +
        "401-402,404-406,408-410,501-510,601-610,701-706,708-710";
    public static readonly string Q8BatchRevision =
        $"lostflag-mainline-bundle/v25;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "prefix=110110;" +
        "stages=101-108,201-203,205-208,301-306,308-310," +
        "401-402,404-406,408-410,501-510,601-610,701-706,708-710,801-810";
    public static readonly string Q9BatchRevision =
        $"lostflag-mainline-bundle/v26;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "prefix=110110;" +
        "stages=101-108,201-203,205-208,301-306,308-310," +
        "401-402,404-406,408-410,501-510,601-610,701-706,708-710,801-810,901-910";
    public static readonly string Q10PartialBatchRevision =
        $"lostflag-mainline-bundle/v27;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "prefix=110110;" +
        "stages=101-108,201-203,205-208,301-306,308-310," +
        "401-402,404-406,408-410,501-510,601-610,701-706,708-710,801-810,901-910;" +
        "next_prefix=110111;next_stages=001-002,005-010";
    public static readonly string Q11PartialBatchRevision =
        $"lostflag-mainline-bundle/v28;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "prefix=110110;" +
        "stages=101-108,201-203,205-208,301-306,308-310," +
        "401-402,404-406,408-410,501-510,601-610,701-706,708-710,801-810,901-910;" +
        "next_prefix=110111;next_stages=001-002,005-010,101-108,110";
    public static readonly string Q12PartialBatchRevision =
        $"lostflag-mainline-bundle/v29;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "batch=q12-partial;published=107";
    public static readonly string Q13PartialBatchRevision =
        $"lostflag-mainline-bundle/v30;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "batch=q13-partial;published=116";
    public static readonly string Q14PartialBatchRevision =
        $"lostflag-mainline-bundle/v31;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "batch=q14-partial;published=125";
    public static readonly string Q15BatchRevision =
        $"lostflag-mainline-bundle/v32;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "batch=q15;published=135";
    public static readonly string Q16BatchRevision =
        $"lostflag-mainline-bundle/v33;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "batch=q16;published=145";
    public static readonly string Q17BatchRevision =
        $"lostflag-mainline-bundle/v34;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "batch=q17;published=155";
    public static readonly string Q18BatchRevision =
        $"lostflag-mainline-bundle/v35;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "batch=q18;published=165";
    public static readonly string Q19ThroughQ21PartialBatchRevision =
        $"lostflag-mainline-bundle/v36;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        "batch=q19-q21-partial;published=189";
    /// <summary>
    /// Current mainline revision. The trailing "published=189" is the inscription
    /// this revision shipped with and is deliberately frozen: it is persisted on
    /// every published content_release row and on every battle ticket's combat
    /// snapshot, so rewriting it would invalidate releases and tickets already in
    /// the database. The live scope is <see cref="PublishedStageIds"/>, which now
    /// covers the whole native mainline; widening a revision's scope only ever
    /// makes <see cref="PublishesStage"/> more permissive, so historical tickets
    /// stay valid. Historical batch revisions above keep their exact scopes.
    /// </summary>
    public static readonly string Revision =
        $"lostflag-mainline-bundle/v37;ledger={MainlineStageLedgerCatalog.RevisionId};" +
        $"native_combat_dependency_ledger={NativeCombatDependencyLedgerCatalog.RevisionId};" +
        "batch=q19-q21-partial;published=189";

    private sealed record ReleaseData(Dictionary<string, int[]> Groups, Dictionary<int, int> Prerequisites);

    private static readonly Lazy<ReleaseData> Data = new(() =>
    {
        var table = CatalogInput.Read<ReleaseData>("mainline");
        if (table.Groups is null || table.Prerequisites is null ||
            !table.Groups.TryGetValue(nameof(PublishedStageIds), out var current) || current.Length == 0 ||
            table.Groups.Values.Any(ids => ids is null || ids.Any(id => id <= 0) || ids.Distinct().Count() != ids.Length))
            throw new InvalidDataException("Invalid mainline stage groups.");
        var active = current.ToHashSet();
        foreach (var id in table.Prerequisites.Keys)
        {
            if (!active.Contains(id)) throw new InvalidDataException("Unknown stage.");
            var seen = new HashSet<int>();
            var stage = id;
            while (table.Prerequisites.TryGetValue(stage, out var parent))
            {
                if (!seen.Add(stage) || !active.Contains(parent))
                    throw new InvalidDataException("Invalid stage prerequisites.");
                stage = parent;
            }
        }
        return table;
    });

    private static IReadOnlyList<int> Group(string name) =>
        Data.Value.Groups.TryGetValue(name, out var stages)
            ? Array.AsReadOnly(stages) : Array.Empty<int>();
    private static IReadOnlyDictionary<int, int> PrerequisiteStageIds => Data.Value.Prerequisites;
    public static IReadOnlyList<int> PublishedStageIds => Group(nameof(PublishedStageIds));
    private static readonly IReadOnlyList<int> NoStages = Array.Empty<int>();
    private static IReadOnlyList<int> Q101Q102StageIds => Group("Q101Q102StageIds");
    private static IReadOnlyList<int> Q101Q102Q103StageIds => Group("Q101Q102Q103StageIds");
    private static IReadOnlyList<int> Q101Q102Q103Q104StageIds => Group("Q101Q102Q103Q104StageIds");
    private static IReadOnlyList<int> Q101Q102Q103Q104Q105StageIds => Group("Q101Q102Q103Q104Q105StageIds");
    private static IReadOnlyList<int> Q101Q102Q103Q104Q105Q106StageIds => Group("Q101Q102Q103Q104Q105Q106StageIds");
    private static IReadOnlyList<int> Q101Q102Q103Q104Q105Q106Q107StageIds => Group("Q101Q102Q103Q104Q105Q106Q107StageIds");
    private static IReadOnlyList<int> Q101Q102Q103Q104Q105Q106Q107Q108StageIds => Group("Q101Q102Q103Q104Q105Q106Q107Q108StageIds");
    private static IReadOnlyList<int> Q101ThroughQ201StageIds => Group("Q101ThroughQ201StageIds");
    private static IReadOnlyList<int> Q101ThroughQ202StageIds => Group("Q101ThroughQ202StageIds");
    private static IReadOnlyList<int> Q101ThroughQ203StageIds => Group("Q101ThroughQ203StageIds");
    private static IReadOnlyList<int> Q101ThroughQ205StageIds => Group("Q101ThroughQ205StageIds");
    private static IReadOnlyList<int> Q101ThroughQ206StageIds => Group("Q101ThroughQ206StageIds");
    private static IReadOnlyList<int> Q101ThroughQ207StageIds => Group("Q101ThroughQ207StageIds");
    private static IReadOnlyList<int> Q101ThroughQ208StageIds => Group("Q101ThroughQ208StageIds");
    private static IReadOnlyList<int> Q101ThroughQ301StageIds => Group("Q101ThroughQ301StageIds");
    private static IReadOnlyList<int> Q101ThroughQ302StageIds => Group("Q101ThroughQ302StageIds");
    public static IReadOnlyList<int> LedgerBatchOneStageIds => Group("LedgerBatchOneStageIds");
    private static IReadOnlyList<int> Q101ThroughLedgerBatchOneStageIds => Group("Q101ThroughLedgerBatchOneStageIds");
    public static IReadOnlyList<int> LedgerBatchTwoStageIds => Group("LedgerBatchTwoStageIds");
    private static IReadOnlyList<int> Q101ThroughLedgerBatchTwoStageIds => Group("Q101ThroughLedgerBatchTwoStageIds");
    public static IReadOnlyList<int> LedgerBatchThreeStageIds => Group("LedgerBatchThreeStageIds");
    private static IReadOnlyList<int> Q101ThroughQ5OrdinaryStageIds => Group("Q101ThroughQ5OrdinaryStageIds");
    public static IReadOnlyList<int> Q5BossBatchStageIds => Group("Q5BossBatchStageIds");
    public static IReadOnlyList<int> Q303BossStageIds => Group("Q303BossStageIds");
    private static IReadOnlyList<int> Q101ThroughQ5BossStageIds => Group("Q101ThroughQ5BossStageIds");
    private static IReadOnlyList<int> Q101ThroughQ303BossStageIds => Group("Q101ThroughQ303BossStageIds");
    public static IReadOnlyList<int> Q6BatchStageIds => Group("Q6BatchStageIds");
    private static IReadOnlyList<int> Q101ThroughQ6BatchStageIds => Group("Q101ThroughQ6BatchStageIds");
    public static IReadOnlyList<int> Q502CorrectionStageIds => Group("Q502CorrectionStageIds");
    private static IReadOnlyList<int> Q101ThroughQ502CorrectionStageIds => Group("Q101ThroughQ502CorrectionStageIds");
    public static IReadOnlyList<int> Q7BatchStageIds => Group("Q7BatchStageIds");
    private static IReadOnlyList<int> Q101ThroughQ7BatchStageIds => Group("Q101ThroughQ7BatchStageIds");
    public static IReadOnlyList<int> Q8BatchStageIds => Group("Q8BatchStageIds");
    private static IReadOnlyList<int> Q101ThroughQ8BatchStageIds => Group("Q101ThroughQ8BatchStageIds");
    public static IReadOnlyList<int> Q9BatchStageIds => Group("Q9BatchStageIds");
    private static IReadOnlyList<int> Q101ThroughQ9BatchStageIds => Group("Q101ThroughQ9BatchStageIds");
    public static IReadOnlyList<int> Q10PartialBatchStageIds => Group("Q10PartialBatchStageIds");
    private static IReadOnlyList<int> Q101ThroughQ10PartialBatchStageIds => Group("Q101ThroughQ10PartialBatchStageIds");
    public static IReadOnlyList<int> Q11PartialBatchStageIds => Group("Q11PartialBatchStageIds");
    private static IReadOnlyList<int> Q101ThroughQ11PartialBatchStageIds => Group("Q101ThroughQ11PartialBatchStageIds");
    public static IReadOnlyList<int> Q12PartialBatchStageIds => Group("Q12PartialBatchStageIds");
    private static IReadOnlyList<int> Q101ThroughQ12PartialBatchStageIds => Group("Q101ThroughQ12PartialBatchStageIds");
    public static IReadOnlyList<int> Q13PartialBatchStageIds => Group("Q13PartialBatchStageIds");
    private static IReadOnlyList<int> Q101ThroughQ13PartialBatchStageIds => Group("Q101ThroughQ13PartialBatchStageIds");
    public static IReadOnlyList<int> Q14PartialBatchStageIds => Group("Q14PartialBatchStageIds");
    private static IReadOnlyList<int> Q101ThroughQ14PartialBatchStageIds => Group("Q101ThroughQ14PartialBatchStageIds");
    public static IReadOnlyList<int> Q15BatchStageIds => Group("Q15BatchStageIds");
    private static IReadOnlyList<int> Q101ThroughQ15BatchStageIds => Group("Q101ThroughQ15BatchStageIds");
    public static IReadOnlyList<int> Q16BatchStageIds => Group("Q16BatchStageIds");
    private static IReadOnlyList<int> Q101ThroughQ16BatchStageIds => Group("Q101ThroughQ16BatchStageIds");
    public static IReadOnlyList<int> Q17BatchStageIds => Group("Q17BatchStageIds");
    private static IReadOnlyList<int> Q101ThroughQ17BatchStageIds => Group("Q101ThroughQ17BatchStageIds");
    public static IReadOnlyList<int> Q18BatchStageIds => Group("Q18BatchStageIds");
    private static IReadOnlyList<int> Q101ThroughQ18BatchStageIds => Group("Q101ThroughQ18BatchStageIds");
    public static IReadOnlyList<int> Q19PartialBatchStageIds => Group("Q19PartialBatchStageIds");
    public static IReadOnlyList<int> Q20PartialBatchStageIds => Group("Q20PartialBatchStageIds");
    public static IReadOnlyList<int> Q21PartialBatchStageIds => Group("Q21PartialBatchStageIds");
    public static IReadOnlyList<int> Q19ThroughQ21PartialBatchStageIds => Group("Q19ThroughQ21PartialBatchStageIds");
    private static IReadOnlyList<int> Q101ThroughQ21PartialBatchStageIds => Group("Q101ThroughQ21PartialBatchStageIds");

    public static bool IsCurrent(string? revision) =>
        string.Equals(revision, Revision, StringComparison.Ordinal);

    public static IReadOnlyList<int> GetPublishedStageIds(string? revision) =>
        string.Equals(revision, Revision, StringComparison.Ordinal)
            ? PublishedStageIds
            : string.Equals(
                revision,
                Q19ThroughQ21PartialBatchRevision,
                StringComparison.Ordinal)
                ? Q101ThroughQ21PartialBatchStageIds
            : string.Equals(revision, Q18BatchRevision, StringComparison.Ordinal)
                ? Q101ThroughQ18BatchStageIds
                : string.Equals(revision, Q17BatchRevision, StringComparison.Ordinal)
                    ? Q101ThroughQ17BatchStageIds
                : string.Equals(revision, Q16BatchRevision, StringComparison.Ordinal)
                    ? Q101ThroughQ16BatchStageIds
                    : string.Equals(revision, Q15BatchRevision, StringComparison.Ordinal)
                        ? Q101ThroughQ15BatchStageIds
                    : string.Equals(revision, Q14PartialBatchRevision, StringComparison.Ordinal)
                        ? Q101ThroughQ14PartialBatchStageIds
                    : string.Equals(revision, Q13PartialBatchRevision, StringComparison.Ordinal)
                        ? Q101ThroughQ13PartialBatchStageIds
                        : string.Equals(revision, Q12PartialBatchRevision, StringComparison.Ordinal)
                            ? Q101ThroughQ12PartialBatchStageIds
                            : string.Equals(revision, Q11PartialBatchRevision, StringComparison.Ordinal)
                                ? Q101ThroughQ11PartialBatchStageIds
                                : string.Equals(revision, Q10PartialBatchRevision, StringComparison.Ordinal)
                                    ? Q101ThroughQ10PartialBatchStageIds
                    : string.Equals(revision, Q9BatchRevision, StringComparison.Ordinal)
                        ? Q101ThroughQ9BatchStageIds
                    : string.Equals(revision, Q8BatchRevision, StringComparison.Ordinal)
                        ? Q101ThroughQ8BatchStageIds
                        : string.Equals(revision, Q7BatchRevision, StringComparison.Ordinal)
                            ? Q101ThroughQ7BatchStageIds
                            : string.Equals(revision, Q502CorrectionRevision, StringComparison.Ordinal)
                                ? Q101ThroughQ502CorrectionStageIds
                                : string.Equals(revision, Q6BatchRevision, StringComparison.Ordinal)
                                    ? Q101ThroughQ6BatchStageIds
                    : string.Equals(revision, Q303BossRevision, StringComparison.Ordinal)
                        ? Q101ThroughQ303BossStageIds
                        : string.Equals(revision, Q5BossBatchRevision, StringComparison.Ordinal)
                            ? Q101ThroughQ5BossStageIds
                            : string.Equals(revision, Q410AndQ5OrdinaryRevision, StringComparison.Ordinal)
                                ? Q101ThroughQ5OrdinaryStageIds
                                : string.Equals(revision, Q310AndLedgerBatchTwoRevision, StringComparison.Ordinal)
                                    ? Q101ThroughLedgerBatchTwoStageIds
                                    : string.Equals(revision, LedgerBatchOneRevision, StringComparison.Ordinal)
                                        ? Q101ThroughLedgerBatchOneStageIds
                                        : string.Equals(revision, Q101ThroughQ302Revision, StringComparison.Ordinal)
                                            ? Q101ThroughQ302StageIds
                : string.Equals(revision, Q101ThroughQ301Revision, StringComparison.Ordinal)
                    ? Q101ThroughQ301StageIds
                : string.Equals(revision, Q101ThroughQ208Revision, StringComparison.Ordinal)
                    ? Q101ThroughQ208StageIds
                    : string.Equals(revision, Q101ThroughQ207Revision, StringComparison.Ordinal)
                        ? Q101ThroughQ207StageIds
                        : string.Equals(revision, Q101ThroughQ206Revision, StringComparison.Ordinal)
                            ? Q101ThroughQ206StageIds
                            : string.Equals(revision, Q101ThroughQ205Revision, StringComparison.Ordinal)
                                ? Q101ThroughQ205StageIds
                                : string.Equals(revision, Q101ThroughQ203Revision, StringComparison.Ordinal)
                                    ? Q101ThroughQ203StageIds
                                    : string.Equals(revision, Q101ThroughQ202Revision, StringComparison.Ordinal)
                                        ? Q101ThroughQ202StageIds
                                        : string.Equals(revision, Q101ThroughQ201Revision, StringComparison.Ordinal)
                                            ? Q101ThroughQ201StageIds
                                            : string.Equals(revision, Q101Q102Q103Q104Q105Q106Q107Q108Revision, StringComparison.Ordinal)
                                                ? Q101Q102Q103Q104Q105Q106Q107Q108StageIds
                                                : string.Equals(revision, Q101Q102Q103Q104Q105Q106Q107Revision, StringComparison.Ordinal)
                                                    ? Q101Q102Q103Q104Q105Q106Q107StageIds
                                                    : string.Equals(revision, Q101Q102Q103Q104Q105Q106Revision, StringComparison.Ordinal)
                                                        ? Q101Q102Q103Q104Q105Q106StageIds
                                                        : string.Equals(revision, Q101Q102Q103Q104Q105Revision, StringComparison.Ordinal)
                                                            ? Q101Q102Q103Q104Q105StageIds
                                                            : string.Equals(revision, Q101Q102Q103Q104Revision, StringComparison.Ordinal)
                                                                ? Q101Q102Q103Q104StageIds
                                                                : string.Equals(revision, Q101Q102Q103Revision, StringComparison.Ordinal)
                                                                    ? Q101Q102Q103StageIds
                                                                    : string.Equals(revision, Q101Q102Revision, StringComparison.Ordinal)
                                                                        ? Q101Q102StageIds
                                                                        : NoStages;

    public static bool PublishesStage(string? revision, int stageId) =>
        GetPublishedStageIds(revision).Contains(stageId);

    public static bool IsManagedStage(int stageId) =>
        PublishedStageIds.Contains(stageId);

    public static bool TryGetPrerequisiteStageId(int stageId, out int prerequisiteStageId)
        => PrerequisiteStageIds.TryGetValue(stageId, out prerequisiteStageId);

    private static readonly Lazy<Dictionary<int, IReadOnlyList<int>>> Successors = new(() =>
        PrerequisiteStageIds.GroupBy(entry => entry.Value, entry => entry.Key)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<int>)g.Order().ToArray()));
    private static IReadOnlyDictionary<int, IReadOnlyList<int>> SuccessorStageIds => Successors.Value;

    /// <summary>
    /// Stages whose only prerequisite is <paramref name="stageId"/>. The battle
    /// settlement response needs these so the client can open the next stage
    /// without a restart.
    /// </summary>
    public static IReadOnlyList<int> GetSuccessorStageIds(int stageId) =>
        SuccessorStageIds.TryGetValue(stageId, out var successors) ? successors : [];

    public static IReadOnlySet<int> GetPrerequisiteStageIds(int stageId)
    {
        var result = new HashSet<int>();
        while (PrerequisiteStageIds.TryGetValue(stageId, out var prerequisiteStageId))
        {
            if (!result.Add(prerequisiteStageId))
            {
                throw new InvalidOperationException(
                    "The mainline prerequisite graph contains a cycle.");
            }

            stageId = prerequisiteStageId;
        }

        return result;
    }

    /// <summary>
    /// Stages a native 7.4.0 clear may legitimately report through the battle-finish
    /// <c>skip_stage_ids</c> batch-clear field.
    /// </summary>
    /// <remarks>
    /// Master unlocks a whole area at once: every stage of chapter N+1 only requires the
    /// last stage of chapter N, so a player may enter a later stage of a chapter while the
    /// earlier stages of that same chapter are still uncleared. The client then reports
    /// those earlier stages as co-cleared ("まとめてクリア"). This set is therefore every
    /// published stage that precedes <paramref name="stageId"/> in its own difficulty
    /// tier, which covers both the sibling stages of the same area and the whole
    /// prerequisite closure. Restricting the field to the prerequisite closure alone
    /// rejected legitimate clears with <c>invalid_battle_finish_skip_stages</c>.
    /// </remarks>
    public static IReadOnlySet<int> GetBatchClearableStageIds(int stageId)
    {
        var result = new HashSet<int>();
        if (!TryGetMainlineStageOrder(stageId, out var areaCode, out var stageNo))
        {
            return result;
        }

        var tier = GetDifficultyTier(areaCode);
        foreach (var candidate in PublishedStageIds)
        {
            if (!TryGetMainlineStageOrder(candidate, out var candidateArea, out var candidateStage))
            {
                continue;
            }

            if (GetDifficultyTier(candidateArea) != tier)
            {
                continue;
            }

            if (candidateArea < areaCode ||
                (candidateArea == areaCode && candidateStage < stageNo))
            {
                result.Add(candidate);
            }
        }

        return result;
    }

    /// <summary>
    /// Reads the area and stage numbers out of a native mainline stage id, whose shape is
    /// <c>1101&lt;area:3&gt;&lt;stage:2&gt;</c> (for example <c>110110601</c> is area 106,
    /// stage 1). The difficulty tier is carried by the area number, not by a separate
    /// digit: 101-142 is ノーマル, 201-242 is ハード and 301-315 is ベリーハード.
    /// </summary>
    private static bool TryGetMainlineStageOrder(
        int stageId,
        out int areaCode,
        out int stageNo)
    {
        areaCode = 0;
        stageNo = 0;
        if (stageId is < 110_100_000 or > 110_199_999)
        {
            return false;
        }

        areaCode = stageId / 100 % 1000;
        stageNo = stageId % 100;
        return stageNo > 0 && GetDifficultyTier(areaCode) != 0;
    }

    private static int GetDifficultyTier(int areaCode) => areaCode switch
    {
        >= 101 and <= 142 => 1,
        >= 201 and <= 242 => 2,
        >= 301 and <= 315 => 3,
        _ => 0
    };

    private const int StageClearConditionType = 4104;

    /// <summary>
    /// Every published stage must carry the prerequisite Master declares, and that
    /// prerequisite must itself be published or the stage can never be reached.
    /// Stages Master leaves unconditional (area 101's opening run) may still be
    /// chained here so the tutorial keeps its shipped sequential order, but no
    /// published stage may contradict Master.
    /// </summary>
    private static void ValidateNativePrerequisiteChain(MainlineStageLedgerCatalog catalog)
    {
        var published = PublishedStageIds.ToHashSet();
        foreach (var stageId in PublishedStageIds)
        {
            if (!catalog.TryGetStage(stageId, out var stage) || stage is null)
            {
                continue;
            }

            var nativeUnlocks = stage.UnlockConditions
                .Where(condition => condition.ConditionType == StageClearConditionType)
                .ToArray();
            if (nativeUnlocks.Length == 0)
            {
                continue;
            }

            if (nativeUnlocks.Length != 1 ||
                nativeUnlocks[0].ConditionValue != 1 ||
                !PrerequisiteStageIds.TryGetValue(stageId, out var prerequisiteStageId) ||
                prerequisiteStageId != nativeUnlocks[0].ConditionId)
            {
                throw new InvalidOperationException(
                    $"Mainline stage {stageId} does not carry Master's declared prerequisite.");
            }

            if (!published.Contains(prerequisiteStageId))
            {
                throw new InvalidOperationException(
                    $"Mainline stage {stageId} requires unpublished prerequisite {prerequisiteStageId}.");
            }
        }
    }

    public static void ValidateSourceLedger(MainlineStageLedgerCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        foreach (var stageId in PublishedStageIds)
        {
            if (!catalog.TryGetStage(stageId, out var stage) ||
                stage is null ||
                !string.Equals(stage.Integrity.Status, "complete", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Mainline release {Revision} requires complete ledger stage {stageId}.");
            }
        }

        ValidateNativePrerequisiteChain(catalog);
    }
}

/// <summary>
/// Exact revision of the implemented Q101 mission projection plus the first
/// event's Master-backed cumulative-point missions and durable claims.
/// </summary>
public static class MissionReleaseCatalog
{
    public const string Q101RewardClaimRevision =
        "lostflag-mission-q101-reward-claim/v3";

    public const string Revision = "lostflag-mission-q101-event1-point-reward-claim/v4";

    public static bool IsSupported(string revision) =>
        string.Equals(revision, Q101RewardClaimRevision, StringComparison.Ordinal) ||
        string.Equals(revision, LaunchEventMissionCatalog.ReleaseRevision, StringComparison.Ordinal) ||
        string.Equals(revision, Revision, StringComparison.Ordinal);

    public static bool IncludesEventPointMissions(string revision) =>
        string.Equals(revision, Revision, StringComparison.Ordinal);

    public static IReadOnlyList<int> MissionIds { get; } = Array.AsReadOnly(
    [
        FirstNormalStageSettlementPolicy.VictoryMissionId,
        FirstNormalStageSettlementPolicy.ThreeSurvivorsMissionId,
        FirstNormalStageSettlementPolicy.FourSurvivorsMissionId
    ]);

    public const bool RewardClaimEnabled = true;
}

/// <summary>
/// Versioned aggregate of reward policies that are currently executable.
/// Gacha and shop settlement revisions remain separate release components.
/// Bump the aggregate whenever the component set or any component policy changes.
/// </summary>
public static class RewardReleaseCatalog
{
    public const string Revision = "lostflag-rewards-aggregate/v39";
    public const string LaunchRevision = "lostflag-rewards-aggregate/v40";

    public static IReadOnlyList<string> ComponentRevisions { get; } = Array.AsReadOnly(
    [
        FirstNormalStageSettlementPolicy.RewardComponentRevision,
        SecondNormalStageSettlementPolicy.RewardComponentRevision,
        ThirdNormalStageSettlementPolicy.RewardComponentRevision,
        FourthNormalStageSettlementPolicy.RewardComponentRevision,
        FifthNormalStageSettlementPolicy.RewardComponentRevision,
        SixthNormalStageSettlementPolicy.RewardComponentRevision,
        SeventhNormalStageSettlementPolicy.RewardComponentRevision,
        EighthNormalStageSettlementPolicy.RewardComponentRevision,
        NinthNormalStageSettlementPolicy.RewardComponentRevision,
        TenthNormalStageSettlementPolicy.RewardComponentRevision,
        EleventhNormalStageSettlementPolicy.RewardComponentRevision,
        Q205NormalStageSettlementPolicy.RewardComponentRevision,
        Q206NormalStageSettlementPolicy.RewardComponentRevision,
        Q207NormalStageSettlementPolicy.RewardComponentRevision,
        Q208NormalStageSettlementPolicy.RewardComponentRevision,
        Q301NormalStageSettlementPolicy.RewardComponentRevision,
        Q302NormalStageSettlementPolicy.RewardComponentRevision,
        BattleSettlementStagePolicy.MainlineLedgerBatchRewardComponentRevision,
        BattleSettlementStagePolicy.EventRewardComponentRevision,
        ActivityStoryRewardPolicy.RewardComponentRevision,
        PermanentExpeditionRewardPolicy.RewardComponentRevision,
        TrainingContentCatalog.RewardComponentRevision,
        TutorialCompletionRewardPolicy.RewardComponentRevision,
        Event1PointMissionCatalog.Revision
    ]);

    public static IReadOnlyList<string> LaunchComponentRevisions { get; } = ComponentRevisions
        .Concat(new[] { LaunchEventMissionCatalog.Revision, LaunchEventStoryRewardCatalog.Revision, LaunchEventLoginBonusCatalog.Revision }).ToArray();

    public static bool IsCurrent(string? revision) =>
        string.Equals(revision, Revision, StringComparison.Ordinal) || string.Equals(revision, LaunchRevision, StringComparison.Ordinal);
}

/// <summary>
/// One immutable shop reference binds the code-owned normal/daily catalog to
/// the dynamic event-shop revision used by the same activity release.
/// </summary>
public sealed record ShopReleaseRevisionBundle(
    string NormalShopRevision,
    string ProductRevision,
    Guid EventShopRevisionId)
{
    public const string Schema = "lostflag-shop-bundle/v1";

    public static string Create(Guid eventShopRevisionId)
    {
        if (eventShopRevisionId == Guid.Empty)
        {
            throw new ArgumentException(
                "An event-shop revision ID is required.",
                nameof(eventShopRevisionId));
        }

        return $"{Schema};normal={NormalShopCatalog.Version};event={eventShopRevisionId:D}";
    }

    public static string Create(Guid eventShopRevisionId, string productRevision)
    {
        if (eventShopRevisionId == Guid.Empty)
        {
            throw new ArgumentException(
                "An event-shop revision ID is required.",
                nameof(eventShopRevisionId));
        }

        if (!NormalShopCatalog.IsSupportedProductLedgerRevision(productRevision))
        {
            throw new ArgumentOutOfRangeException(
                nameof(productRevision),
                "The normal-shop product revision is not supported.");
        }

        return $"{Schema};normal={NormalShopCatalog.Version};products={productRevision};event={eventShopRevisionId:D}";
    }

    public static bool TryParse(string? value, out ShopReleaseRevisionBundle? bundle)
    {
        bundle = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var parts = value.Split(';', StringSplitOptions.None);
        if (parts.Length is not 3 and not 4 ||
            !string.Equals(parts[0], Schema, StringComparison.Ordinal) ||
            !string.Equals(
                parts[1],
                $"normal={NormalShopCatalog.Version}",
                StringComparison.Ordinal))
        {
            return false;
        }

        var productRevision = NormalShopCatalog.ProductLedgerRevision;
        var eventPart = parts[2];
        if (parts.Length == 4)
        {
            if (!parts[2].StartsWith("products=", StringComparison.Ordinal))
            {
                return false;
            }

            productRevision = parts[2]["products=".Length..];
            eventPart = parts[3];
        }

        if (!NormalShopCatalog.IsSupportedProductLedgerRevision(productRevision) ||
            !eventPart.StartsWith("event=", StringComparison.Ordinal))
        {
            return false;
        }

        var eventRevisionText = eventPart["event=".Length..];
        if (!Guid.TryParseExact(eventRevisionText, "D", out var eventShopRevisionId) ||
            eventShopRevisionId == Guid.Empty)
        {
            return false;
        }

        bundle = new ShopReleaseRevisionBundle(
            NormalShopCatalog.Version,
            productRevision,
            eventShopRevisionId);
        return true;
    }
}
