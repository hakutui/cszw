using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NormalGachaRecoveryGateServiceTests
{
    [Fact]
    public async Task MissingResourcesBlockTheCandidate()
    {
        var service = new NormalGachaRecoveryGateService(
            new InMemoryNormalGachaRecoveryGateStore(),
            path => path != "Gacha/40001/button.pack");

        var candidate = await service.AssessAsync(
            40001,
            17,
            "capture/normal-gacha/40001/button-17",
            ["Gacha/40001/background.pack", "Gacha/40001/button.pack"],
            new DateTimeOffset(2026, 8, 26, 10, 0, 0, TimeSpan.Zero),
            CancellationToken.None);

        Assert.Equal(NormalGachaRecoveryGateState.Blocked, candidate.State);
        Assert.Equal(["Gacha/40001/button.pack"], candidate.MissingResourcePaths);
        Assert.Equal("Required resource paths are missing.", candidate.BlockingReason);
    }

    [Fact]
    public async Task MissingProtocolEvidenceBlocksTheCandidate()
    {
        var service = new NormalGachaRecoveryGateService(
            new InMemoryNormalGachaRecoveryGateStore(),
            _ => true);

        var candidate = await service.AssessAsync(
            40001,
            17,
            null,
            ["Gacha/40001/background.pack"],
            new DateTimeOffset(2026, 8, 26, 10, 0, 0, TimeSpan.Zero),
            CancellationToken.None);

        Assert.Equal(NormalGachaRecoveryGateState.Blocked, candidate.State);
        Assert.Empty(candidate.MissingResourcePaths);
        Assert.Null(candidate.ProtocolEvidenceReference);
        Assert.Equal("Protocol evidence reference is required.", candidate.BlockingReason);
    }

    [Fact]
    public async Task CompleteEvidenceProducesEvidenceCompleteState()
    {
        var store = new InMemoryNormalGachaRecoveryGateStore();
        var service = new NormalGachaRecoveryGateService(store, _ => true);
        var createdAt = new DateTimeOffset(2026, 8, 26, 10, 0, 0, TimeSpan.Zero);

        var candidate = await service.AssessAsync(
            40001,
            17,
            "capture/normal-gacha/40001/button-17",
            ["Gacha/40001/background.pack", "Gacha/40001/button.pack"],
            createdAt,
            CancellationToken.None);

        Assert.Equal(NormalGachaRecoveryGateState.EvidenceComplete, candidate.State);
        Assert.Equal(40001, candidate.PoolId);
        Assert.Equal(17, candidate.ButtonId);
        Assert.Equal("capture/normal-gacha/40001/button-17", candidate.ProtocolEvidenceReference);
        Assert.Equal(
            ["Gacha/40001/background.pack", "Gacha/40001/button.pack"],
            candidate.RequiredResourcePaths);
        Assert.Empty(candidate.MissingResourcePaths);
        Assert.Null(candidate.BlockingReason);
        Assert.Equal(candidate.CandidateId, (await store.GetAsync(
            candidate.CandidateId,
            CancellationToken.None))!.CandidateId);
    }

    [Fact]
    public async Task EmptyResourceClosureRemainsBlocked()
    {
        var service = new NormalGachaRecoveryGateService(
            new InMemoryNormalGachaRecoveryGateStore(),
            _ => true);

        var candidate = await service.AssessAsync(
            40001,
            17,
            "capture/normal-gacha/40001/button-17",
            [],
            new DateTimeOffset(2026, 8, 26, 10, 0, 0, TimeSpan.Zero),
            CancellationToken.None);

        Assert.Equal(NormalGachaRecoveryGateState.Blocked, candidate.State);
        Assert.Equal("At least one required resource path is required.", candidate.BlockingReason);
    }

    [Fact]
    public void GateStatesDoNotIncludePublished()
    {
        Assert.Equal(
            [
                NormalGachaRecoveryGateState.Draft,
                NormalGachaRecoveryGateState.Blocked,
                NormalGachaRecoveryGateState.EvidenceComplete
            ],
            Enum.GetValues<NormalGachaRecoveryGateState>());
    }

    [Fact]
    public void CandidateTimestampMustBeUtc()
    {
        Assert.Throws<ArgumentException>(() =>
            NormalGachaRecoveryGateCandidate.CreateDraft(
                40001,
                17,
                ["Gacha/40001/background.pack"],
                new DateTimeOffset(2026, 8, 26, 18, 0, 0, TimeSpan.FromHours(8))));
    }
}
