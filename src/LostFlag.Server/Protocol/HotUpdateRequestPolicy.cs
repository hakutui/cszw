namespace LostFlag.Server.Protocol;

internal static class HotUpdateRequestPolicy
{
    public static bool IsHotUpdate(PathString path) =>
        path.StartsWithSegments("/resources") || path.StartsWithSegments("/client-patches") ||
        path == "/api/general/resource_packages" || path == "/api0000/general/resource_packages";
}
