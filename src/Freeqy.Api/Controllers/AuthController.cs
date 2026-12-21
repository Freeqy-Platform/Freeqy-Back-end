using System.Security.Claims;
using Freeqy.Api.Infrastructure;
using Freeqy.Application.Features.Auth;
using Freeqy.Domain.Users;
using Mediator;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Freeqy.Infrastructure.Email;

namespace Freeqy.Api.Controllers;

[Route("api/v1/auth")]
[EnableRateLimiting(RateLimitPolicies.Authentication)]
public sealed class AuthController(ISender sender) : ApiController
{
    /// <summary>Creates an account and sends a confirmation email.</summary>
    [HttpPost("register")]
    [ProducesResponseType<RegisterResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Register(RegisterCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command with { IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString() }, cancellationToken),
            userId => StatusCode(StatusCodes.Status201Created, new RegisterResponse(userId)));

    [HttpPost("confirm-email")]
    public async Task<IActionResult> ConfirmEmail(ConfirmEmailCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), NoContent);

    /// <summary>Always returns 204, whether or not the email is registered.</summary>
    [HttpPost("resend-confirmation-email")]
    public async Task<IActionResult> ResendConfirmation(ResendEmailConfirmationCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), NoContent);

    [HttpPost("login")]
    [ProducesResponseType<AuthResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Login(LoginCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), Ok);

    /// <summary>Exchanges a refresh token for a new token pair. The old refresh token stops working.</summary>
    [HttpPost("refresh")]
    [ProducesResponseType<AuthResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Refresh(RefreshTokenCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), Ok);

    /// <summary>Logout: revokes the refresh token.</summary>
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(RevokeRefreshTokenCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), NoContent);

    /// <summary>Always returns 204, whether or not the email is registered.</summary>
    [HttpPost("forgot-password")]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), NoContent);

    [HttpPost("reset-password")]
    public async Task<IActionResult> ResetPassword(ResetPasswordCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), NoContent);

    public sealed record RegisterResponse(Guid UserId);
}

/// <summary>
/// OAuth sign-in (Google, GitHub). The browser is redirected to the provider, comes back to
/// <c>callback</c>, and is then sent to the frontend with a one-time code. The frontend swaps that
/// code for tokens with <c>POST exchange</c>, so tokens never appear in a URL.
/// </summary>
[Route("api/v1/auth/external")]
[EnableRateLimiting(RateLimitPolicies.Authentication)]
public sealed class ExternalAuthController(
    ISender sender,
    SignInManager<User> signInManager,
    IMemoryCache cache,
    IOptions<AppUrlOptions> appUrls) : ApiController
{
    private static readonly string[] Providers = ["Google", "GitHub"];
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(2);

    private string FrontendUrl => appUrls.Value.FrontendUrl.TrimEnd('/');

    [HttpGet("{provider}")]
    public async Task<IActionResult> Challenge(string provider)
    {
        var scheme = Providers.FirstOrDefault(p => p.Equals(provider, StringComparison.OrdinalIgnoreCase));
        var schemes = await signInManager.GetExternalAuthenticationSchemesAsync();
        if (scheme is null || schemes.All(s => s.Name != scheme))
            return NotFound();

        var redirectUrl = Url.Action(nameof(Callback));
        var properties = signInManager.ConfigureExternalAuthenticationProperties(scheme, redirectUrl);
        return Challenge(properties, scheme);
    }

    [HttpGet("callback")]
    public async Task<IActionResult> Callback(CancellationToken cancellationToken)
    {
        var info = await signInManager.GetExternalLoginInfoAsync();
        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);

        if (info is null)
            return Redirect($"{FrontendUrl}/login?error=external_login_failed");

        var principal = info.Principal;
        var (firstName, lastName) = ReadNames(principal);

        var command = new ExternalLoginCommand(
            info.LoginProvider,
            info.ProviderKey,
            principal.FindFirstValue(ClaimTypes.Email) ?? string.Empty,
            firstName,
            lastName,
            principal.FindFirstValue("urn:github:login"));

        var result = await sender.Send(command, cancellationToken);
        if (result.IsFailure)
            return Redirect($"{FrontendUrl}/login?error={Uri.EscapeDataString(result.Error.Code)}");

        var code = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        cache.Set(CacheKey(code), result.Value, CodeLifetime);

        return Redirect($"{FrontendUrl}/login?code={code}");
    }

    /// <summary>Swaps the one-time code from the callback redirect for the token pair. Each code works once.</summary>
    [HttpPost("exchange")]
    [ProducesResponseType<AuthResponse>(StatusCodes.Status200OK)]
    public IActionResult Exchange(ExchangeCodeRequest request)
    {
        var key = CacheKey(request.Code);
        if (!cache.TryGetValue(key, out AuthResponse? response) || response is null)
            return Problem(UserErrors.InvalidExternalLogin);

        cache.Remove(key);
        return Ok(response);
    }

    public sealed record ExchangeCodeRequest(string Code);

    private static string CacheKey(string code) => $"oauth-code:{code}";

    private static (string? First, string? Last) ReadNames(ClaimsPrincipal principal)
    {
        var first = principal.FindFirstValue(ClaimTypes.GivenName);
        var last = principal.FindFirstValue(ClaimTypes.Surname);
        if (!string.IsNullOrWhiteSpace(first))
            return (first, last);

        // GitHub only gives a full name
        var parts = (principal.FindFirstValue(ClaimTypes.Name) ?? string.Empty).Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        return (parts.ElementAtOrDefault(0), parts.ElementAtOrDefault(1));
    }
}
