using System.Globalization;
using LostFlag.Server.Configuration;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Endpoints;

public static class ClientVersionFilter
{
    public const string HeaderName = "X-LostFlag-Version-Code";

    public static int ReadVersion(HttpRequest request) =>
        int.TryParse(request.Headers[HeaderName], NumberStyles.None, CultureInfo.InvariantCulture, out var code)
            && code > 0 ? code : 0;
}
