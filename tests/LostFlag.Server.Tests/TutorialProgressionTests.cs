using LostFlag.Server.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class TutorialProgressionTests
{
    [Theory]
    [InlineData(TutorialRunMode.Restoration, false, 0, true)]
    [InlineData(TutorialRunMode.Restoration, false, 19, true)]
    [InlineData(TutorialRunMode.Restoration, true, 0, false)]
    [InlineData(TutorialRunMode.Restoration, true, 5, false)]
    [InlineData(TutorialRunMode.Restoration, true, 19, false)]
    [InlineData(TutorialRunMode.Restoration, false, 20, false)]
    [InlineData(TutorialRunMode.Restoration, true, 20, false)]
    [InlineData(TutorialRunMode.Restoration, true, 75, false)]
    [InlineData(TutorialRunMode.CompatibilitySkip, false, 0, false)]
    [InlineData(TutorialRunMode.CompatibilitySkip, false, 20, false)]
    [InlineData(TutorialRunMode.CompatibilitySkip, true, 5, false)]
    [InlineData(TutorialRunMode.CompatibilitySkip, true, 20, false)]
    public void CreationBootstrapIsLimitedToUncreatedIncompleteRestorationSaves(
        TutorialRunMode mode,
        bool isCreated,
        int introductionCheckpoint,
        bool expected)
    {
        Assert.Equal(
            expected,
            TutorialProgression.RequiresCreationBootstrap(
                mode,
                isCreated,
                introductionCheckpoint));
    }
}
