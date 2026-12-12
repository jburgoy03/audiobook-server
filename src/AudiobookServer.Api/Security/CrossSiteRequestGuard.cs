namespace AudiobookServer.Api.Security;

/// <summary>
/// Refuses state-changing browser requests that come from another origin.
///
/// SameSite=Strict keeps the cookie off requests from other *sites*, but
/// deanburgoyne.dev and audiobooks.deanburgoyne.dev are the same site, so a page on any
/// sibling subdomain could still post a form here with the cookie attached. JSON
/// endpoints were already safe (a cross-origin JSON post needs a CORS preflight, and
/// nothing allows one); the gap was the body-less POSTs: reset-password, disable,
/// enable, scan, fetch blurb, logout. Self-hosters often run Jellyfin, Sonarr and the
/// like on sibling subdomains, which makes this matter more for them than for this
/// server.
///
/// The rule, for POST, PUT, PATCH and DELETE under /api:
/// - A bearer request passes. Its credential is a header a cross-origin page can't
///   attach without a preflight, so it can't be forged this way.
/// - Sec-Fetch-Site, which every current browser sends and pages can't set: only
///   same-origin (or none: typed by the user, e.g. a bookmark) passes.
/// - No Sec-Fetch-Site (an older browser): an Origin header, if present, must match the
///   request's own scheme and host.
/// - Neither header: not a browser (curl, the Android app, tests). Passes; such a
///   client has no ambient cookie to abuse.
/// </summary>
public sealed class CrossSiteRequestGuard(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http)
    {
        if (IsUnsafe(http.Request.Method) &&
            http.Request.Path.StartsWithSegments("/api") &&
            !IsBearer(http.Request) &&
            !IsSameOrigin(http.Request))
        {
            await Results.Problem(
                    "Cross-origin requests aren't accepted.",
                    statusCode: StatusCodes.Status403Forbidden)
                .ExecuteAsync(http);
            return;
        }

        await next(http);
    }

    private static bool IsUnsafe(string method) =>
        HttpMethods.IsPost(method) || HttpMethods.IsPut(method) ||
        HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);

    private static bool IsBearer(HttpRequest request) =>
        request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSameOrigin(HttpRequest request)
    {
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0)
            return site is "same-origin" or "none";

        var origin = request.Headers.Origin.ToString();
        if (origin.Length == 0)
            return true;

        // Scheme and host as the request saw them, after UseForwardedHeaders (so https
        // behind the tunnel). "null" (sandboxed frames, some redirects) never matches.
        return Uri.TryCreate(origin, UriKind.Absolute, out var parsed) &&
               string.Equals(parsed.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(parsed.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }
}
