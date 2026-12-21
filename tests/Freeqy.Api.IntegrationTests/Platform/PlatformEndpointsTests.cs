using System.Net;
using Freeqy.Api.IntegrationTests.Infrastructure;

namespace Freeqy.Api.IntegrationTests.Platform;

[Collection(ApiCollection.Name)]
public sealed class PlatformEndpointsTests(FreeqyApiFactory factory)
{
    private const string CorrelationHeader = "X-Correlation-Id";

    private static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values)
            ? values.Single()
            : throw new ShouldAssertException($"Header {name} is missing.");

    [Fact]
    public async Task Api_responses_carry_security_headers()
    {
        var response = await factory.CreateClient().GetAsync("/api/v1/catalog/tracks");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        Header(response, "X-Content-Type-Options").ShouldBe("nosniff");
        Header(response, "X-Frame-Options").ShouldBe("DENY");
        Header(response, "Referrer-Policy").ShouldBe("no-referrer");
        Header(response, "Content-Security-Policy").ShouldBe("default-src 'none'; frame-ancestors 'none'");
        Header(response, "Permissions-Policy").ShouldContain("camera=()");
        Header(response, "Permissions-Policy").ShouldContain("microphone=()");
        Header(response, "Permissions-Policy").ShouldContain("geolocation=()");
        response.Headers.Contains("Strict-Transport-Security").ShouldBeFalse(); // Production only
        response.Headers.Contains("Server").ShouldBeFalse();
    }

    [Fact]
    public async Task Error_responses_carry_security_headers_too()
    {
        var response = await factory.CreateClient().GetAsync("/api/v1/users/me");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        Header(response, "X-Content-Type-Options").ShouldBe("nosniff");
        Header(response, "Content-Security-Policy").ShouldBe("default-src 'none'; frame-ancestors 'none'");
        Header(response, CorrelationHeader).ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Valid_correlation_id_is_echoed()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add(CorrelationHeader, "client-abc_123.x");

        var response = await factory.CreateClient().SendAsync(request);

        Header(response, CorrelationHeader).ShouldBe("client-abc_123.x");
    }

    [Theory]
    [InlineData("has spaces in it")]
    [InlineData("<script>")]
    public async Task Unsafe_correlation_id_is_replaced(string unsafeValue)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.TryAddWithoutValidation(CorrelationHeader, unsafeValue);

        var response = await factory.CreateClient().SendAsync(request);

        var id = Header(response, CorrelationHeader);
        id.ShouldNotBe(unsafeValue);
        id.ShouldMatch("^[A-Za-z0-9._-]{1,64}$");
    }

    [Fact]
    public async Task Too_long_correlation_id_is_replaced()
    {
        var tooLong = new string('a', 65);
        var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add(CorrelationHeader, tooLong);

        var response = await factory.CreateClient().SendAsync(request);

        Header(response, CorrelationHeader).ShouldNotBe(tooLong);
    }

    [Fact]
    public async Task Correlation_id_is_generated_when_missing()
    {
        var client = factory.CreateClient();

        var first = Header(await client.GetAsync("/health"), CorrelationHeader);
        var second = Header(await client.GetAsync("/health"), CorrelationHeader);

        first.ShouldMatch("^[A-Za-z0-9._-]{1,64}$");
        second.ShouldNotBe(first);
    }

    [Theory]
    [InlineData("/health")]
    [InlineData("/health/ready")]
    public async Task Health_endpoints_are_anonymous_and_healthy(string path)
    {
        var response = await factory.CreateClient().GetAsync(path);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldBe("Healthy");
    }
}
