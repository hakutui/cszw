using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Resources;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.RateLimiting;

namespace LostFlag.Server.Endpoints;

public static class StartupEndpoints
{
    public const string ResourcePackagesRateLimitPolicy = "resource-packages";

    public static IEndpointRouteBuilder MapLostFlagStartupEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/general/startup",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StartupFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Fixed,
                    codec,
                    store,
                    flow.StartupAsync,
                    loggerFactory));

        group.MapPost(
            "/general/term",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StartupFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Fixed,
                    codec,
                    store,
                    flow.GeneralTermAsync,
                    loggerFactory));

        group.MapPost(
            "/general/privacy_policy",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StartupFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Fixed,
                    codec,
                    store,
                    flow.GeneralPrivacyPolicyAsync,
                    loggerFactory));

        group.MapPost(
            "/user/auth",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StartupFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Fixed,
                    codec,
                    store,
                    flow.AuthAsync,
                    loggerFactory));

        group.MapPost(
            "/user/create",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StartupFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.FixedAccount,
                    codec,
                    store,
                    flow.CreateAsync,
                    loggerFactory));

        group.MapPost(
            "/user/legal_read",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StartupFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Account,
                    codec,
                    store,
                    flow.LegalReadAsync,
                    loggerFactory));

        group.MapPost(
            "/user/name",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StartupFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Account,
                    codec,
                    store,
                    flow.UserNameAsync,
                    loggerFactory));

        group.MapPost(
            "/user/login",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StartupFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Account,
                    codec,
                    store,
                    flow.LoginAsync,
                    loggerFactory));

        group.MapPost(
            "/general/resource_packages",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StartupFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.FixedAccount,
                    codec,
                    store,
                    flow.ResourcePackagesAsync,
                    loggerFactory,
                    ProtocolCodec.ResourcePackagesMaxRequestBodyBytes))
            .RequireRateLimiting(ResourcePackagesRateLimitPolicy);

        group.MapPost(
            "/tutorial/introduction_checkpoint",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StartupFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Account,
                    codec,
                    store,
                    flow.IntroductionCheckpointAsync,
                    loggerFactory));

        group.MapPost(
            "/tutorial/introduction_finish",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StartupFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Account,
                    codec,
                    store,
                    flow.IntroductionFinishAsync,
                    loggerFactory));

        group.MapPost(
            "/tutorial/function_checked",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StartupFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.FunctionCheckedAsync,
                    loggerFactory));

        group.MapPost(
            "/user/favorite_unit",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StartupFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.FavoriteUnitAsync,
                    loggerFactory));

        group.MapPost(
            "/user/preload",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StartupFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.PreloadAsync,
                    loggerFactory));

        group.MapPost(
            "/user/home",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StartupFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.HomeAsync,
                    loggerFactory));

        return endpoints;
    }

}
