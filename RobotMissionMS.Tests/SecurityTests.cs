using System.Net.Http.Headers;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>Security holes found by the 11/12 audit, kept closed.</summary>
[Collection("api")]
public sealed class SecurityTests(ApiFixture api)
{
    [Fact]
    public async Task Access_token_stops_working_right_after_logout()
    {
        var user = await api.LoginAsync(await api.AddOperatorAsync());
        Assert.Equal(200, (await user.GetAsync("/floors")).Status);
        Assert.Equal(200, (await user.PostAsync("/auth/logout", new { refreshToken = user.RefreshToken })).Status);
        (await user.GetAsync("/floors")).IsProblem(401, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task Other_sessions_of_the_same_user_keep_working_after_one_logout()
    {
        var name = await api.AddOperatorAsync();
        var first = await api.LoginAsync(name);
        var second = await api.LoginAsync(name);
        await first.PostAsync("/auth/logout", new { refreshToken = first.RefreshToken });
        Assert.Equal(200, (await second.GetAsync("/floors")).Status);
    }

    [Fact]
    public async Task Answers_carry_security_headers()
    {
        using var response = await api.RawClient().GetAsync("/api/v1/auth/password-rules");
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task Template_weather_endpoint_is_gone()
    {
        using var response = await api.RawClient().GetAsync("/WeatherForecast");
        Assert.Equal(404, (int)response.StatusCode);
    }

    [Theory]
    [InlineData("/api/v1/imports")]
    [InlineData("/api/v1/floors/F2/map-versions")]
    public async Task Upload_without_sign_in_says_401_not_415(string path)
    {
        using var body = new StringContent("{}", new MediaTypeHeaderValue("application/json"));
        using var response = await api.RawClient().PostAsync(path, body);
        Assert.Equal(401, (int)response.StatusCode);
    }
}
