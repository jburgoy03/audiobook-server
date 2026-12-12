using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace AudiobookServer.Api.Security;

/// <summary>
/// A per-address limit on the endpoints that check a passphrase or a refresh token:
/// login, refresh and change-password.
///
/// Why in the API when Cloudflare has a rule: the Cloudflare rule matched the path
/// "/api/auth/login" exactly, and ASP.NET routing ignores case and a trailing slash, so
/// "/API/auth/login" reached the endpoint unthrottled (found 2026-12-12). A limit
/// attached to the endpoint applies however the path is spelled. It also covers the
/// Tailscale address and self-hosters without a proxy, and change-password, which no
/// proxy rule covered.
///
/// It doesn't replace Identity's lockout (5 failures per account, then 5 minutes): that
/// limits guesses per account from everywhere; this limits guesses per address across
/// every account (password spraying). Neither stops a distributed attacker from keeping
/// a known account locked out; that's the cost of lockout.
///
/// Partitioned by the client address as UseForwardedHeaders resolved it, so the trusted
/// proxy configuration (TrustedProxies) must be right, or everyone behind the proxy
/// shares one partition.
/// </summary>
public static class AuthRateLimiting
{
    public const string Policy = "auth";

    /// <summary>Attempts per address per window. Ten a minute is plenty for a person mistyping.</summary>
    public const int PermitLimit = 10;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public static IServiceCollection AddAuthRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(o =>
        {
            o.AddPolicy(Policy, http =>
            {
                // No address at all happens only in-process (the integration tests'
                // TestServer); a real connection always has one. Not limited there, so the
                // shared test host isn't throttled; RateLimitTests supplies addresses.
                if (http.Connection.RemoteIpAddress is not { } address)
                    return RateLimitPartition.GetNoLimiter("no-address");

                return RateLimitPartition.GetFixedWindowLimiter(PartitionKey(address), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = PermitLimit,
                    Window = Window,
                    QueueLimit = 0,
                    AutoReplenishment = true,
                });
            });

            o.OnRejected = async (context, ct) =>
            {
                var response = context.HttpContext.Response;
                response.StatusCode = StatusCodes.Status429TooManyRequests;
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();

                // The same ProblemDetails shape as every other error, with the message the
                // web client already shows for a lockout.
                await Results.Problem(
                        "Too many attempts. Try again in a minute.",
                        statusCode: StatusCodes.Status429TooManyRequests)
                    .ExecuteAsync(context.HttpContext);
            };
        });

        return services;
    }

    /// <summary>
    /// IPv4 addresses as they are; IPv6 by /64, because one household or one cloud
    /// machine usually holds a whole /64 and could otherwise rotate through it.
    /// IPv4-mapped IPv6 (::ffff:1.2.3.4) is treated as the IPv4 address it carries.
    /// </summary>
    public static string PartitionKey(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
            return address.ToString();

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }
}
