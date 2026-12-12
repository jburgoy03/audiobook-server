namespace AudiobookServer.Api.Security;

/// <summary>
/// Response headers that tell the browser what this app never does, so an injected
/// script, a sniffed file or a framing page has less to work with. Defense in depth:
/// nothing here fixes a bug, it limits what one could do.
///
/// The Content-Security-Policy matches the built web client: its own scripts, styles,
/// fonts and images only; covers from the API or data: URIs; audio from the API;
/// requests to the API only. 'unsafe-inline' for styles because React's style={...}
/// props are inline style attributes (a handful: progress bars, cover sizes). No inline
/// scripts are allowed: the Vite build has none.
///
/// Not sent in development: the HTML there comes from Vite (whose dev client needs
/// inline scripts), and Vite doesn't pass these through anyway.
///
/// Note: Cloudflare Web Analytics, if switched on for the zone, injects a script from
/// static.cloudflareinsights.com, which this policy blocks (a console error, no other
/// effect). Turn the analytics off, or add that host to script-src.
/// </summary>
public sealed class SecurityHeaders(RequestDelegate next)
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; " +
        "script-src 'self'; " +
        "style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data:; " +
        "media-src 'self'; " +
        "font-src 'self'; " +
        "connect-src 'self'; " +
        "object-src 'none'; " +
        "base-uri 'none'; " +
        "form-action 'self'; " +
        "frame-ancestors 'none'";

    public Task InvokeAsync(HttpContext http)
    {
        http.Response.OnStarting(() =>
        {
            var headers = http.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "same-origin";
            headers["Cross-Origin-Opener-Policy"] = "same-origin";
            headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
            headers.ContentSecurityPolicy = ContentSecurityPolicy;
            return Task.CompletedTask;
        });

        return next(http);
    }
}
