using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Resources;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Tests;

internal static class SpecializedRankingTestServices
{
    public static IServiceCollection AddRankingSnapshots(this IServiceCollection services, string contentRoot) =>
        services.AddSingleton(provider =>
        {
            var units = provider.GetRequiredService<AlphaPlayableUnitCatalog>();
            return new NativeUnitParameterCalculator(units,
                UnitRankUpCatalog.LoadFromContentRoot(contentRoot, units),
                UnitPromotionCatalog.LoadFromContentRoot(contentRoot, units));
        }).AddSingleton(_ => TotalWarEventBoostCatalog.Load()).AddSingleton(provider =>
        {
            var environment = new HostingEnvironment { ContentRootPath = contentRoot };
            var resources = new ResourceCatalog(environment, Options.Create(new ResourceCatalogOptions()),
                NullLogger<ResourceCatalog>.Instance);
            return new EquipmentProtocolProjection(new EquipmentCatalogService(environment, resources),
                EquipmentProgressionCatalog.LoadFromContentRoot(contentRoot));
        });
}
