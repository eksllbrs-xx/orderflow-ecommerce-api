using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc;
using OrderFlow.Api.Features.Auth;
using OrderFlow.IntegrationTests.Infrastructure;

namespace OrderFlow.IntegrationTests;

public sealed class AuthTests(ContainersFixture containers) : IDisposable
{
    private readonly OrderFlowApiFactory _factory = new(containers);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_customer_registers_signs_in_and_reads_their_profile()
    {
        var client = _factory.CreateClient();

        var register = await client.RegisterAsync(" Ana.Cruz@Example.com ", fullName: "Ana Cruz");
        var login = await client.LoginAsync("ana.cruz@example.com");
        var token = (await login.Content.ReadFromJsonAsync<AuthResponse>(Ct))!;
        var me = await client.WithBearer(token.AccessToken).GetFromJsonAsync<UserResponse>("/api/auth/me", Ct);

        Assert.Equal(HttpStatusCode.Created, register.StatusCode);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal("ana.cruz@example.com", me!.Email);
        Assert.Equal("Customer", me.Role);
    }

    [Fact]
    public async Task Registering_the_same_email_twice_returns_409()
    {
        var client = _factory.CreateClient();
        await client.RegisterAsync("twice@example.com");

        var again = await client.RegisterAsync("TWICE@example.com");

        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Wrong_password_and_unknown_email_get_the_same_answer()
    {
        var client = _factory.CreateClient();
        await client.RegisterAsync("known@example.com");

        var wrongPassword = await client.LoginAsync("known@example.com", "Wrong-password-1");
        var unknownEmail = await client.LoginAsync("nobody@example.com");

        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknownEmail.StatusCode);
        var a = await wrongPassword.Content.ReadFromJsonAsync<ProblemDetails>(Ct);
        var b = await unknownEmail.Content.ReadFromJsonAsync<ProblemDetails>(Ct);
        Assert.Equal((a!.Status, a.Title, a.Detail), (b!.Status, b.Title, b.Detail));
    }

    [Fact]
    public async Task Short_passwords_and_bad_emails_are_rejected_with_field_errors()
    {
        var response = await _factory.CreateClient().RegisterAsync("not-an-email", password: "short");
        var body = await response.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Email", body, StringComparison.Ordinal);
        Assert.Contains("Password", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_seeded_admin_can_sign_in_with_the_admin_role()
    {
        var admin = await _factory.NewAdminAsync();

        var me = await admin.GetFromJsonAsync<UserResponse>("/api/auth/me", Ct);

        Assert.Equal("Admin", me!.Role);
    }

    [Fact]
    public async Task Requests_without_a_valid_token_are_rejected()
    {
        var anonymous = await _factory.CreateClient().GetAsync("/api/auth/me", Ct);
        var forged = await _factory.CreateClient().WithBearer("not.a.jwt").GetAsync("/api/auth/me", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, forged.StatusCode);
    }

    [Fact]
    public async Task Auth_endpoints_are_rate_limited_per_client()
    {
        using var strict = new OrderFlowApiFactory(containers, new Dictionary<string, string?> { ["Auth:RateLimitPermitLimit"] = "3" });
        var client = strict.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            statuses.Add((await client.LoginAsync("someone@example.com")).StatusCode);
        }

        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests], statuses);
    }

    [Fact]
    public async Task Access_tokens_stop_working_after_their_lifetime()
    {
        var customer = await _factory.NewCustomerAsync();

        _factory.Time.Advance(TimeSpan.FromMinutes(59));
        var nearlyExpired = await customer.GetAsync("/api/auth/me", Ct);
        _factory.Time.Advance(TimeSpan.FromMinutes(2)); // 61 minutes: past the 60-minute lifetime and the 30 s skew
        var expired = await customer.GetAsync("/api/auth/me", Ct);

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Unauthorized), (nearlyExpired.StatusCode, expired.StatusCode));
    }

    public void Dispose() => _factory.Dispose();
}
