namespace Household.Api.Helpers;

public static class ClientAddress
{
    /// <summary>
    /// Behind the web container every request shares its address. These two headers are overwritten by the
    /// proxies on the way in, unlike X-Forwarded-For, which keeps whatever the client sent.
    /// </summary>
    public static string? Of(HttpContext context)
    {
        foreach (var header in new[] { "CF-Connecting-IP", "X-Real-IP" })
        {
            var value = context.Request.Headers[header].ToString();
            if (value.Length is > 0 and <= 64) return value;
        }

        return context.Connection.RemoteIpAddress?.ToString();
    }
}
