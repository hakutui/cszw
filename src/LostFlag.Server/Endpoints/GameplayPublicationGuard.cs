using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Endpoints;

internal static class GameplayPublicationGuard
{
    public static void RequireNewAction(IServiceProvider services, GameplayMode mode)
    {
        var publication = services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value;
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        // Conquest has no recovered native directory or entry projection. Do
        // not let an environment flag accidentally turn its placeholder
        // routes into a public feature; the guard is reopened only when the
        // approved native catalog is added in a later candidate.
        var allowed = mode == GameplayMode.Conquest
            ? false
            : publication.AllowsRequest(mode, now);
        if (!allowed)
            throw new ProtocolException("gameplay_not_published", "该玩法当前未开放。");
    }
}
