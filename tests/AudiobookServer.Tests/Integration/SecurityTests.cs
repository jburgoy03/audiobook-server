using System.Net;
using System.Net.Http.Json;
using AudiobookServer.Api.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AudiobookServer.Tests.Integration;

/// <summary>
/// The 2026-12-12 hardening: the login rate limit (whatever the path's spelling), the
/// cross-origin check on state-changing requests, and the response headers.
/// </summary>
[Collection(ApiCollection.Name)]
[Trait("Category", "Integration")]
public sealed class SecurityTests(ApiFixture api)
{
    // ---- Rate limiting ----

    [Fact]
    public async Task Login_is_limited_per_address_however_the_path_is_spelled()
    {
        await using var factory = WithClientAddresses();
        using var client = factory.CreateClient();

        // Spellings that reached the endpoint past the old Cloudflare rule. One address,
        // one budget, whichever spelling is used.
        var paths = new[] { "/api/auth/login", "/API/auth/login", "/api/auth/login/", "/Api/Auth/Login" };
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < AuthRateLimiting.PermitLimit + 2; i++)
        {
            using var request = Login(paths[i % paths.Length], "203.0.113.10");
            statuses.Add((await client.SendAsync(request)).StatusCode);
        }

        Assert.All(statuses.Take(AuthRateLimiting.PermitLimit), s => Assert.Equal(HttpStatusCode.Unauthorized, s));
        Assert.All(statuses.Skip(AuthRateLimiting.PermitLimit), s => Assert.Equal(HttpStatusCode.TooManyRequests, s));
    }

    [Fact]
    public async Task A_rejected_attempt_says_when_to_retry_and_other_addresses_are_unaffected()
    {
        await using var factory = WithClientAddresses();
        using var client = factory.CreateClient();

        for (var i = 0; i < AuthRateLimiting.PermitLimit; i++)
        {
            using var request = Login("/api/auth/login", "203.0.113.20");
            await client.SendAsync(request);
        }

        using (var limited = Login("/api/auth/login", "203.0.113.20"))
        {
            var response = await client.SendAsync(limited);
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.True(response.Headers.RetryAfter is not null);
        }

        using var other = Login("/api/auth/login", "203.0.113.21");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(other)).StatusCode);
    }

    [Fact]
    public async Task A_forged_forwarded_address_from_an_untrusted_sender_is_ignored()
    {
        // Only listed proxies are believed. A client that invents a new X-Forwarded-For
        // per request still shares its real address's budget.
        await using var factory = WithClientAddresses();
        using var client = factory.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < AuthRateLimiting.PermitLimit + 1; i++)
        {
            using var request = Login("/api/auth/login", "203.0.113.30");
            request.Headers.Add("X-Forwarded-For", $"198.51.100.{i + 1}");
            statuses.Add((await client.SendAsync(request)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
    }

    [Fact]
    public void IPv6_addresses_share_a_budget_per_64()
    {
        Assert.Equal(
            AuthRateLimiting.PartitionKey(IPAddress.Parse("2001:db8:1:2:aaaa::1")),
            AuthRateLimiting.PartitionKey(IPAddress.Parse("2001:db8:1:2:bbbb::2")));
        Assert.NotEqual(
            AuthRateLimiting.PartitionKey(IPAddress.Parse("2001:db8:1:2::1")),
            AuthRateLimiting.PartitionKey(IPAddress.Parse("2001:db8:1:3::1")));
        Assert.Equal("192.0.2.7", AuthRateLimiting.PartitionKey(IPAddress.Parse("::ffff:192.0.2.7")));
    }

    // ---- Cross-origin requests ----

    [Theory]
    [InlineData("cross-site")]
    [InlineData("same-site")] // a sibling subdomain: the case SameSite=Strict doesn't cover
    public async Task A_cross_origin_post_with_the_cookie_is_refused(string secFetchSite)
    {
        var (name, password) = await DisposableUserAsync();
        using var admin = await api.CookieClientAsync();
        var id = await api.UserIdAsync(name);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/users/{id}/disable");
        request.Headers.Add("Sec-Fetch-Site", secFetchSite);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.SendAsync(request)).StatusCode);

        // Nothing happened: the account still signs in.
        using var anonymous = api.CreateClient();
        var login = await anonymous.PostAsJsonAsync("/api/auth/login", new { username = name, password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    [Fact]
    public async Task An_older_browser_is_checked_by_origin()
    {
        using var admin = await api.CookieClientAsync();

        using var foreign = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
        foreign.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.SendAsync(foreign)).StatusCode);

        // TestServer's own origin is http://localhost.
        using var own = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
        own.Headers.Add("Origin", "http://localhost");
        Assert.Equal(HttpStatusCode.NoContent, (await admin.SendAsync(own)).StatusCode);
    }

    [Fact]
    public async Task Same_origin_and_bearer_requests_pass()
    {
        using var admin = await api.CookieClientAsync();
        using var sameOrigin = new HttpRequestMessage(HttpMethod.Post, $"/api/libraries/{Guid.NewGuid()}/scan");
        sameOrigin.Headers.Add("Sec-Fetch-Site", "same-origin");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.SendAsync(sameOrigin)).StatusCode);

        // A bearer token is a header no cross-origin page can attach, so the header
        // check doesn't apply, even with a hostile-looking Sec-Fetch-Site.
        using var bearer = await api.BearerClientAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/libraries/{Guid.NewGuid()}/scan");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        Assert.Equal(HttpStatusCode.NotFound, (await bearer.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Reads_are_never_refused_by_the_origin_check()
    {
        using var admin = await api.CookieClientAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(request)).StatusCode);
    }

    // ---- Headers ----

    [Theory]
    [InlineData("/api/server-info")]
    [InlineData("/api/books")] // a 401 carries them too
    public async Task Responses_carry_the_security_headers(string path)
    {
        using var client = api.CreateClient();
        using var response = await client.GetAsync(path);

        Assert.Equal("nosniff", Single(response, "X-Content-Type-Options"));
        Assert.Equal("DENY", Single(response, "X-Frame-Options"));
        Assert.Equal("same-origin", Single(response, "Referrer-Policy"));
        Assert.Equal(SecurityHeaders.ContentSecurityPolicy, Single(response, "Content-Security-Policy"));
    }

    // ---- Helpers ----

    private static string Single(HttpResponseMessage response, string name) =>
        Assert.Single(response.Headers.TryGetValues(name, out var values) ? values : Enumerable.Empty<string>());

    private static HttpRequestMessage Login(string path, string clientAddress)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            // A name that doesn't exist: a 401 each time, and no account gets locked.
            Content = JsonContent.Create(new { username = "no-such-user-ratelimit", password = "not a real passphrase" }),
        };
        request.Headers.Add(RemoteAddressFromHeader.Header, clientAddress);
        return request;
    }

    private async Task<(string Name, string Password)> DisposableUserAsync()
    {
        var name = "csrf-" + Guid.NewGuid().ToString("N")[..8];
        const string password = "a passphrase for this test";
        await api.CreateUserAsync(name, password);
        return (name, password);
    }

    /// <summary>
    /// A second host over the same database whose requests carry a client address
    /// (TestServer's have none, and the limiter leaves those alone).
    /// </summary>
    private WebApplicationFactory<Program> WithClientAddresses() =>
        api.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddSingleton<IStartupFilter, RemoteAddressFromHeader>()));
}

/// <summary>Sets the connection's remote address from a test header, before the app's own middleware.</summary>
public sealed class RemoteAddressFromHeader : IStartupFilter
{
    public const string Header = "X-Test-Remote-Address";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((HttpContext http, RequestDelegate nextMiddleware) =>
        {
            if (IPAddress.TryParse(http.Request.Headers[Header].ToString(), out var address))
                http.Connection.RemoteIpAddress = address;
            return nextMiddleware(http);
        });
        next(app);
    };
}
