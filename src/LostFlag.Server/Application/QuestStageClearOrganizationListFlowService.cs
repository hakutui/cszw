using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Serves the recovered, read-only clear-organization projection for the
/// published first normal stage and the read-only training-list boundary.
/// </summary>
public sealed class QuestStageClearOrganizationListFlowService(
    IPlayerStore playerStore,
    ITrainingReadStore trainingStore,
    AlphaPlayableUnitCatalog unitCatalog,
    ContentReleaseRequestSnapshotAccessor contentReleaseSnapshots)
{
    public async Task<FlowResponse> ListAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        RequireCapturedBody(request.Body);

        // The static client contract proves only a non-null empty list. No
        // clear organization, task, asset, activity, or friend state is
        // recovered or changed by this read-only projection.
        return new FlowResponse(
            new JsonObject { ["stage_clear_organization_list"] = new JsonArray() },
            player);
    }

    public async Task<FlowResponse> ListTrainingAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        var stageId = RequireTrainingBody(request.Body);
        RequirePublishedTrainingStage(stageId);
        var deck = await trainingStore.GetLastClearDeckAsync(
            player.UserId,
            stageId,
            cancellationToken);
        var organizations = new JsonArray();
        if (deck.Count > 0)
        {
            var units = new JsonArray();
            foreach (var position in deck.OrderBy(entry => entry.Position))
            {
                var owned = player.Units.SingleOrDefault(unit => unit.UnitId == position.UnitId);
                if (owned is null)
                {
                    continue;
                }

                _ = unitCatalog.TryGetUnit(position.UnitId, out var catalogUnit);
                units.Add(new JsonObject
                {
                    ["id"] = position.UnitId.ToString(CultureInfo.InvariantCulture),
                    ["name"] = catalogUnit?.ApprovedChineseName ?? position.UnitId.ToString(
                        CultureInfo.InvariantCulture),
                    ["level"] = owned.Level.ToString(CultureInfo.InvariantCulture),
                    ["rank"] = owned.UnitRank.ToString(CultureInfo.InvariantCulture),
                    ["promotion_level"] = owned.PromotionLevel.ToString(CultureInfo.InvariantCulture),
                    ["deck_pos"] = position.Position.ToString(CultureInfo.InvariantCulture),
                    ["synonyms"] = new JsonArray()
                });
            }

            organizations.Add(new JsonObject
            {
                ["units"] = units,
                ["clear_user_rank"] = player.UserRank.ToString(
                    CultureInfo.InvariantCulture),
                ["total_power"] = "0"
            });
        }

        return new FlowResponse(
            new JsonObject { ["stage_clear_organization_list"] = organizations },
            player);
    }

    private async Task<PlayerRecord> RequireAuthorizedSessionAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required.");
        }

        // The shared protocol codec may be relaxed in diagnostics. This
        // gameplay read boundary always requires the exact current game
        // access token and session ID.
        var player = await playerStore.GetAuthorizedAsync(
            request.Player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken);
        return player ?? throw new ProtocolException(
            "unauthorized",
            "The stage clear organization request session is not valid.");
    }

    private static void RequireCapturedBody(JsonObject body)
    {
        if (ProtocolBodyGuard.DomainKeyCount(body) != 2 ||
            body["stage_id"] is not JsonValue stageIdValue ||
            !stageIdValue.TryGetValue<int>(out var stageId) ||
            stageId != QuestOptions.FirstNormalStageId ||
            body["isTraining"] is not JsonValue isTrainingValue ||
            !isTrainingValue.TryGetValue<bool>(out var isTraining) ||
            isTraining)
        {
            throw new ProtocolException(
                "invalid_stage_clear_organization_list_body",
                "Only the captured non-training first-stage request is supported.");
        }
    }

    private static int RequireTrainingBody(JsonObject body)
    {
        if (ProtocolBodyGuard.DomainKeyCount(body) != 2 ||
            body["stage_id"] is not JsonValue stageIdValue ||
            !stageIdValue.TryGetValue<int>(out var stageId) ||
            !TrainingContentCatalog.TryGetStage(stageId, out _) ||
            body["isTraining"] is not JsonValue isTrainingValue ||
            !isTrainingValue.TryGetValue<bool>(out var isTraining) ||
            !isTraining)
        {
            throw new ProtocolException(
                "invalid_training_stage_clear_organization_list_body",
                "演习通关编队请求无效。");
        }

        return stageId;
    }

    private void RequirePublishedTrainingStage(int stageId)
    {
        var requestSnapshot = contentReleaseSnapshots.Current;
        var revision = requestSnapshot?.Revision;
        if (requestSnapshot?.RequiresPublishedRelease == true && revision is null)
        {
            throw new ProtocolException(
                "content_release_training_unavailable",
                "演习内容版本暂不可用，请稍后重试。");
        }

        var trainingRevision = revision?.Snapshot.TrainingRevision ??
            TrainingReleaseCatalog.Revision;
        if (!TrainingReleaseCatalog.PublishesStage(trainingRevision, stageId))
        {
            throw new ProtocolException(
                "content_release_training_unavailable",
                "演习内容版本暂不可用，请稍后重试。");
        }
    }
}
