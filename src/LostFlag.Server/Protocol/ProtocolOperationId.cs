using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace LostFlag.Server.Protocol;

internal static class ProtocolOperationId
{
    private const string HeaderName = "X-LF-Operation-Id";

    public static string? Read(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(HeaderName, out StringValues values))
        {
            return null;
        }

        if (values.Count != 1)
        {
            throw Invalid();
        }

        var rawValue = values[0];
        if (rawValue is null)
        {
            throw Invalid();
        }

        var value = TrimAsciiWhitespace(rawValue);
        if (!PlayerOperationIdPolicy.IsValid(value))
        {
            throw Invalid();
        }

        return value;
    }

    private static ProtocolException Invalid() =>
        new("operation_id_invalid", "操作编号格式无效。");

    private static string TrimAsciiWhitespace(string value)
    {
        var start = 0;
        while (start < value.Length && IsAsciiWhitespace(value[start]))
        {
            start++;
        }

        var end = value.Length;
        while (end > start && IsAsciiWhitespace(value[end - 1]))
        {
            end--;
        }

        return start == 0 && end == value.Length ? value : value[start..end];
    }

    private static bool IsAsciiWhitespace(char value) =>
        value is ' ' or '\t' or '\n' or '\r' or '\f' or '\v';

}
