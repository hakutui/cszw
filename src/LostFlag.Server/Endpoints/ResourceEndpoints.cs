using LostFlag.Server.Resources;
using Microsoft.Net.Http.Headers;

namespace LostFlag.Server.Endpoints;

public static class ResourceEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagResourceEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapMethods(
            "/resources/{**resourcePath}",
            [HttpMethods.Get, HttpMethods.Head],
            (string? resourcePath, ResourceCatalog catalog) =>
            {
                if (!catalog.TryGetStaticFile(resourcePath, out var resource))
                {
                    return Results.NotFound();
                }

                var file = new FileInfo(resource.AbsolutePath);
                if (!file.Exists || file.Length != resource.Package.FileSize)
                {
                    return Results.NotFound();
                }

                var entityTag = new EntityTagHeaderValue(
                    $"\"sha512-{resource.Package.FileHash}\"");
                return Results.Stream(
                    File.OpenRead(resource.AbsolutePath),
                    contentType: "application/octet-stream",
                    entityTag: entityTag,
                    enableRangeProcessing: true);
            });

        return endpoints;
    }
}
