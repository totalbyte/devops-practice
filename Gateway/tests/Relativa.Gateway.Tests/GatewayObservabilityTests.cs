using System.Net;

namespace Relativa.Gateway.Tests;

public sealed class GatewayObservabilityTests(GatewayFactory factory) : IClassFixture<GatewayFactory>
{
    [Fact]
    public async Task Metrics_CountRequestsByMethodRouteAndStatus()
    {
        var client = factory.CreateClient();
        await client.GetAsync("/version");

        var metrics = await client.GetStringAsync("/metrics");

        var line = metrics.Split('\n').Single(l =>
            l.StartsWith("http_requests_received_total{", StringComparison.Ordinal) && l.Contains("endpoint=\"/version\""));
        Assert.Contains("code=\"200\"", line);
        Assert.Contains("method=\"GET\"", line);
        Assert.Contains("http_request_duration_seconds_bucket{", metrics);
    }

    [Fact]
    public async Task Metrics_SkipHealthAndMetricsEndpoints()
    {
        var client = factory.CreateClient();
        await client.GetAsync("/health");
        await client.GetAsync("/metrics");

        var metrics = await client.GetStringAsync("/metrics");

        Assert.DoesNotContain("endpoint=\"/health\"", metrics);
        Assert.DoesNotContain("endpoint=\"/metrics\"", metrics);
    }

    [Fact]
    public async Task FailRate_InjectsServerErrorsButKeepsHealthAndMetrics()
    {
        using var failing = factory.WithWebHostBuilder(builder => builder.UseSetting("FAIL_RATE", "1"));
        var client = failing.CreateClient();

        var version = await client.GetAsync("/version");

        Assert.Equal(HttpStatusCode.InternalServerError, version.StatusCode);
        Assert.Contains("injected failure", await version.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/metrics")).StatusCode);
    }

    [Fact]
    public async Task FailRate_ZeroByDefault()
    {
        var client = factory.CreateClient();

        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/version")).StatusCode);
        }
    }
}
