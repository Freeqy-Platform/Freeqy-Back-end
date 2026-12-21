using Freeqy.Api.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace Freeqy.Api.IntegrationTests.Platform;

/// <summary>Pure tests (no host, no database).</summary>
public sealed class ProductionSecretsValidatorTests
{
    // Dummy values shaped like real settings, for the validator only
    private static Dictionary<string, string?> Complete() => new()
    {
        ["Jwt:Key"] = new string('k', 32),
        ["ConnectionStrings:Database"] = "Server=db;Database=Freeqy",
        ["App:FrontendUrl"] = "https://freeqy.example",
        ["Cors:AllowedOrigins:0"] = "https://freeqy.example",
        ["Cloudinary:CloudName"] = "cloud",
        ["Cloudinary:ApiKey"] = "key",
        ["Cloudinary:ApiSecret"] = "secret",
        ["Smtp:Host"] = "smtp.example",
        ["Smtp:FromAddress"] = "no-reply@freeqy.example",
        ["Authentication:Google:ClientId"] = "google-id",
        ["Authentication:Google:ClientSecret"] = "google-secret",
        ["Authentication:GitHub:ClientId"] = "github-id",
        ["Authentication:GitHub:ClientSecret"] = "github-secret"
    };

    private static SecretsValidationResult Validate(Dictionary<string, string?> values) =>
        ProductionSecretsValidator.Validate(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

    [Fact]
    public void Complete_configuration_is_valid_without_warnings()
    {
        var result = Validate(Complete());

        result.IsValid.ShouldBeTrue(string.Join("; ", result.Errors));
        result.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public void Empty_configuration_lists_every_required_key()
    {
        var result = Validate([]);

        result.IsValid.ShouldBeFalse();
        var all = string.Join("\n", result.Errors);
        foreach (var key in new[]
                 {
                     "Jwt:Key", "ConnectionStrings:Database", "App:FrontendUrl", "Cors:AllowedOrigins",
                     "Cloudinary:CloudName", "Cloudinary:ApiKey", "Cloudinary:ApiSecret", "Smtp:Host", "Smtp:FromAddress"
                 })
            all.ShouldContain(key);

        // Unconfigured OAuth providers are optional: warnings, not errors
        all.ShouldNotContain("Authentication:");
        result.Warnings.Count(w => w.Contains("sign-in is off")).ShouldBe(2);
    }

    [Fact]
    public void Short_jwt_key_is_an_error()
    {
        var values = Complete();
        values["Jwt:Key"] = "too-short";

        Validate(values).Errors.ShouldHaveSingleItem().ShouldContain("at least 32");
    }

    [Fact]
    public void Relative_frontend_url_is_an_error()
    {
        var values = Complete();
        values["App:FrontendUrl"] = "freeqy";

        Validate(values).Errors.ShouldHaveSingleItem().ShouldContain("App:FrontendUrl");
    }

    [Fact]
    public void Partly_configured_provider_is_an_error()
    {
        var values = Complete();
        values["Authentication:GitHub:ClientSecret"] = "";

        Validate(values).Errors.ShouldHaveSingleItem().ShouldContain("Authentication:GitHub:ClientSecret");
    }

    [Fact]
    public void Smtp_user_without_password_is_an_error()
    {
        var values = Complete();
        values["Smtp:UserName"] = "mailer";

        Validate(values).Errors.ShouldHaveSingleItem().ShouldContain("Smtp:Password");
    }

    [Fact]
    public void Localhost_frontend_and_origins_refuse_to_start()
    {
        var values = Complete();
        values["App:FrontendUrl"] = "http://localhost:5173";
        values["Cors:AllowedOrigins:0"] = "http://127.0.0.1:5173";

        var result = Validate(values);

        result.IsValid.ShouldBeFalse();
        result.Errors.Count(e => e.Contains("localhost")).ShouldBe(2);
    }

    [Fact]
    public void Placeholder_jwt_key_from_env_example_refuses_to_start()
    {
        var values = Complete();
        values["Jwt:Key"] = "change-me-to-a-long-random-secret-key-123";

        var result = Validate(values);

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.Contains("placeholder"));
    }
}
