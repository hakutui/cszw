using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class ProfileEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagProfileEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);
        group.MapPost(
                "/user/profile",
                (
                    HttpContext context,
                    ProtocolCodec codec,
                    IPlayerStore store,
                    ProfileFlowService flow,
                    ILoggerFactory loggerFactory) =>
                    ProtocolEndpointExecutor.ExecuteAsync(
                        context,
                        ProtocolKeyMode.Session,
                        codec,
                        store,
                        flow.GetAsync,
                        loggerFactory));

        group.MapPost(
                "/user/comment",
                (
                    HttpContext context,
                    ProtocolCodec codec,
                    IPlayerStore store,
                    ProfileCaptureFlowService flow,
                    ILoggerFactory loggerFactory) =>
                    ProtocolEndpointExecutor.ExecuteAsync(
                        context,
                        ProtocolKeyMode.Session,
                        codec,
                        store,
                        flow.CaptureCommentAsync,
                        loggerFactory));

        group.MapPost(
                "/user/profile_setting",
                (
                    HttpContext context,
                    ProtocolCodec codec,
                    IPlayerStore store,
                    ProfileCaptureFlowService flow,
                    ILoggerFactory loggerFactory) =>
                    ProtocolEndpointExecutor.ExecuteAsync(
                        context,
                        ProtocolKeyMode.Session,
                        codec,
                        store,
                        flow.CaptureProfileSettingAsync,
                        loggerFactory));

        group.MapPost(
                "/user/get_cooperation_status",
                (
                    HttpContext context,
                    ProtocolCodec codec,
                    IPlayerStore store,
                    UserCooperationStatusFlowService flow,
                    ILoggerFactory loggerFactory) =>
                    ProtocolEndpointExecutor.ExecuteAsync(
                        context,
                        ProtocolKeyMode.Session,
                        codec,
                        store,
                        flow.GetAsync,
                        loggerFactory));

        return endpoints;
    }
}
