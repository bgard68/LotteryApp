using System.Net;
using Microsoft.AspNetCore.Hosting;

namespace Lottery.Api.Tests;

/// <summary>
/// Who the rate limiter thinks is calling, with the host's own forwarded-headers
/// switch on, off and absent. ASPNETCORE_FORWARDEDHEADERS_ENABLED=true (config
/// key ForwardedHeaders_Enabled) makes the framework add its own pass at the
/// front of the pipeline; a second pass would consume the next
/// X-Forwarded-For entry, which the caller wrote. Bursts are six requests
/// against a permit of two, as in <see cref="RateLimitTests"/>, so a
/// fixed-window boundary cannot make them flaky.
/// </summary>
public sealed class ForwardedHeadersTests(LotteryApiFactory factory) : IClassFixture<LotteryApiFactory>
{
    private const int Burst = 6;

    public static TheoryData<string?> SwitchValues => [null, "false", "true", "TRUE"];

    private HttpClient CreateClient(string? hostSwitch) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimit:PermitPerMinute", "2");
            builder.UseSetting("AllowedHosts", "localhost;lottery.example");
            if (hostSwitch is not null)
                builder.UseSetting("ForwardedHeaders_Enabled", hostSwitch);
        }).CreateClient();

    private static async Task<HttpStatusCode[]> SendBurstAsync(HttpClient client, Func<int, string> forwardedFor)
    {
        var statuses = new HttpStatusCode[Burst];
        for (var i = 0; i < Burst; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/");
            request.Headers.Add("X-Forwarded-For", forwardedFor(i));
            using var response = await client.SendAsync(request);
            statuses[i] = response.StatusCode;
        }

        return statuses;
    }

    [Theory]
    [MemberData(nameof(SwitchValues))]
    public async Task CallerWrittenEntries_NeverBuyAFreshBudget(string? hostSwitch)
    {
        using var client = CreateClient(hostSwitch);

        var statuses = await SendBurstAsync(client, i => $"9.9.9.{i + 1}, 198.51.100.9");

        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
    }

    [Theory]
    [MemberData(nameof(SwitchValues))]
    public async Task PlatformAppendedEntry_IsTheOneThatIdentifiesTheCaller(string? hostSwitch)
    {
        // The opposite failure: no pass at all (or one too many, landing on the
        // constant left-hand entry) puts every caller in a single partition.
        using var client = CreateClient(hostSwitch);

        var statuses = await SendBurstAsync(client, i => $"9.9.9.9, 198.51.100.{i + 1}");

        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.OK, status));
    }

    [Theory]
    [MemberData(nameof(SwitchValues))]
    public async Task ForwardedScheme_IsStillHonored(string? hostSwitch)
    {
        // HSTS is emitted only for requests the app believes arrived over HTTPS,
        // and never for localhost, so it exposes the scheme the pipeline sees.
        using var client = CreateClient(hostSwitch);

        using var forwardedHttps = await SendWithSchemeAsync(client, "https");
        using var forwardedHttp = await SendWithSchemeAsync(client, "http");

        Assert.True(forwardedHttps.Headers.Contains("Strict-Transport-Security"));
        Assert.False(forwardedHttp.Headers.Contains("Strict-Transport-Security"));
    }

    private static async Task<HttpResponseMessage> SendWithSchemeAsync(HttpClient client, string scheme)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://lottery.example/");
        request.Headers.Add("X-Forwarded-Proto", scheme);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task IPv6Addresses_InOneSlash64_ShareABudget()
    {
        // One subscriber normally holds a whole /64, so a per-address budget
        // would hand them 2^64 of them.
        using var client = CreateClient(hostSwitch: null);

        var statuses = await SendBurstAsync(client, i => $"2001:db8:0:1:{i + 1:x}::{i + 1:x}");

        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
    }

    [Fact]
    public async Task IPv6Addresses_InDifferentSlash64s_GetIndependentBudgets()
    {
        using var client = CreateClient(hostSwitch: null);

        var statuses = await SendBurstAsync(client, i => $"2001:db8:0:{i + 1:x}::1");

        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.OK, status));
    }

    [Fact]
    public async Task IPv4MappedAddresses_AreCountedAsIPv4_NotAsOneSlash64()
    {
        // ::ffff:a.b.c.d all sits in a single /64: grouping it like native IPv6
        // would put every IPv4 caller in one partition.
        using var client = CreateClient(hostSwitch: null);

        var statuses = await SendBurstAsync(client, i => $"::ffff:198.51.100.{i + 1}");

        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.OK, status));
    }
}
