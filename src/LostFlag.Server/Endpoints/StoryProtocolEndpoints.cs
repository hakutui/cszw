using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class StoryProtocolEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagStoryProtocolEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/story/episode_finish",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StoryFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.FinishEpisodeAsync,
                    loggerFactory));

        return endpoints;
    }
}
