using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace AudiobookServer.Api.Security;

/// <summary>
/// Which proxies may tell the API who the client is (X-Forwarded-For) and whether the
/// request was HTTPS (X-Forwarded-Proto).
///
/// Until 2026-12 every sender was trusted. That was harmless while nothing read the
/// client address, but the login rate limiter partitions by it: trusting anyone would
/// let a client pick a fresh "address" per request and never be limited.
///
/// Configured as CIDR ranges and single addresses:
///
///   ForwardedHeaders:KnownNetworks:0 = 172.19.0.0/16   (e.g. the tunnel's Docker network)
///   ForwardedHeaders:KnownProxies:0  = 10.0.0.5
///
/// With neither set, ASP.NET's default applies: loopback only. That suits development
/// (Vite's proxy is on localhost) and a self-hoster whose reverse proxy runs on the same
/// host. Behind a proxy on another address, leaving this unset costs two things: the
/// auth cookie loses its Secure flag (the API sees plain HTTP), and every visitor shares
/// the proxy's address, so they share one login rate limit.
/// </summary>
public static class TrustedProxies
{
    public static IServiceCollection AddTrustedProxies(this IServiceCollection services, IConfiguration config)
    {
        var networks = config.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [];
        var proxies = config.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];

        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

            // Only the nearest hop is believed: the proxy we trust appends the address it
            // saw; anything further left in the header was written by the client.
            o.ForwardLimit = 1;

            foreach (var network in networks.Where(n => !string.IsNullOrWhiteSpace(n)))
            {
                if (!System.Net.IPNetwork.TryParse(network.Trim(), out var parsed))
                    throw new InvalidOperationException(
                        $"ForwardedHeaders:KnownNetworks has '{network}', which isn't a CIDR range like 172.19.0.0/16.");
                o.KnownIPNetworks.Add(parsed);
            }

            foreach (var proxy in proxies.Where(p => !string.IsNullOrWhiteSpace(p)))
            {
                if (!IPAddress.TryParse(proxy.Trim(), out var parsed))
                    throw new InvalidOperationException(
                        $"ForwardedHeaders:KnownProxies has '{proxy}', which isn't an IP address.");
                o.KnownProxies.Add(parsed);
            }
        });

        return services;
    }
}
