using LostFlag.Server.Endpoints;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RuinSupportBusinessErrorTests
{
    [Theory]
    [InlineData("/api/rescue/battle_start")]
    [InlineData("/api0000/rescue/battle_start")]
    public void RescueCooldownCanCloseDialog(string path) =>
        Assert.True(RescueBusinessError.IsRecoverable(path, "rescue_mercenary_cooldown"));

    [Theory]
    [InlineData("/api/rescue/battle_start")]
    [InlineData("/api0000/rescue/battle_start")]
    [InlineData("/api/rescue/save_decks")]
    [InlineData("/api0000/rescue/save_decks")]
    public void StaleRescueSupportCanCloseDialog(string path) =>
        Assert.True(RescueBusinessError.IsRecoverable(path, "rescue_mercenary_unavailable"));

    [Theory]
    [InlineData("/api/ruin/battle_start")]
    [InlineData("/api0000/ruin/battle_start")]
    public void PendingCommissionIsRecoverableOnRuinStartOnly(string path) =>
        Assert.True(RescueBusinessError.IsRecoverable(path, "rescue_request_in_progress"));

    [Theory]
    [InlineData("/api/ruin/battle_finish", "rescue_request_in_progress")]
    [InlineData("/api/ruin/battle_start", "rescue_mercenary_cooldown")]
    [InlineData("/api/rescue/battle_finish", "rescue_mercenary_cooldown")]
    [InlineData("/api/rescue/save_decks", "rescue_mercenary_cooldown")]
    [InlineData("/api/rescue/battle_finish", "rescue_mercenary_unavailable")]
    [InlineData("/api/rescue/battle_start", "invalid_battle_start_mercenary")]
    [InlineData("/api/rescue/battle_start", "invalid_rescue_mercenary")]
    [InlineData("/api/rescue/save_decks", "unauthorized")]
    [InlineData("/api0000/ruin/exploration_start", "rescue_request_in_progress")]
    [InlineData("/api0000/ruin/battle_start", "unauthorized")]
    [InlineData("/api0000/ruin/battle_start", "invalid_battle_start_mercenary")]
    [InlineData("/api0000/ruin/battle_start", "ruin_operation_conflict")]
    [InlineData("/api0000/ruin/battle_start", "rescue_target_unavailable")]
    public void OtherRoutesAndFailuresRetainErrorPath(string path, string code) =>
        Assert.False(RescueBusinessError.IsRecoverable(path, code));
}
