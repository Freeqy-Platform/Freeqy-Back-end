using System.Buffers.Text;
using System.Text;
using FluentValidation;
using Freeqy.Domain.Common;
using Microsoft.AspNetCore.Identity;

namespace Freeqy.Application.Features.Auth;

internal static class IdentityCodes
{
    /// <summary>Identity tokens contain '+' and '/', so they are Base64Url-encoded before going into links.</summary>
    public static string Encode(string token) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(token));

    /// <summary>Returns null when the code isn't valid Base64Url (tampered or truncated link).</summary>
    public static string? Decode(string code)
    {
        try
        {
            return Encoding.UTF8.GetString(Base64Url.DecodeFromChars(code));
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

internal static class IdentityResultExtensions
{
    public static ValidationError ToValidationError(this IdentityResult result) =>
        new(result.Errors
            .GroupBy(e => e.Code)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Description).ToArray()));
}

internal static class AuthRules
{
    public const int PasswordMinLength = 8;

    public static IRuleBuilderOptions<T, string> StrongPassword<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty()
            .MinimumLength(PasswordMinLength)
            .Matches("[A-Z]").WithMessage("Password must contain an uppercase letter.")
            .Matches("[a-z]").WithMessage("Password must contain a lowercase letter.")
            .Matches("[0-9]").WithMessage("Password must contain a digit.")
            .Matches("[^a-zA-Z0-9]").WithMessage("Password must contain a symbol.");

    public static IRuleBuilderOptions<T, string> ValidUserName<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty()
            .Length(3, 30)
            .Matches("^[a-zA-Z0-9_.-]+$")
            .WithMessage("Username can only contain letters, numbers, dots, hyphens and underscores.");
}
