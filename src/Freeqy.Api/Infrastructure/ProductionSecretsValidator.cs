namespace Freeqy.Api.Infrastructure;

/// <summary>Missing or broken settings (the API must not start) and warnings (it starts, a feature is off).</summary>
public sealed record SecretsValidationResult(IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)
{
    public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// Checked at startup in Production only: every secret comes from environment variables or a secret store, and a
/// missing one should stop the API with a clear message instead of failing on the first request.
/// Required: <c>Jwt:Key</c> (32+ characters), <c>ConnectionStrings:Database</c>, <c>App:FrontendUrl</c>,
/// <c>Cors:AllowedOrigins</c>, Cloudinary and SMTP. Optional: Google and GitHub sign-in (a half-configured provider is
/// an error; an unconfigured one is a warning) and Seq.
/// </summary>
public static class ProductionSecretsValidator
{
    public const int MinJwtKeyLength = 32;

    public static SecretsValidationResult Validate(IConfiguration configuration)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        var jwtKey = configuration["Jwt:Key"];
        if (string.IsNullOrWhiteSpace(jwtKey))
            errors.Add("Jwt:Key is missing.");
        else if (jwtKey.Length < MinJwtKeyLength)
            errors.Add($"Jwt:Key must be at least {MinJwtKeyLength} characters.");
        else if (IsPlaceholder(jwtKey))
            errors.Add("Jwt:Key is the placeholder from .env.example; generate a random one.");

        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("Database")))
            errors.Add("ConnectionStrings:Database is missing.");

        var frontendUrl = configuration["App:FrontendUrl"];
        if (string.IsNullOrWhiteSpace(frontendUrl))
            errors.Add("App:FrontendUrl is missing.");
        else if (!Uri.TryCreate(frontendUrl, UriKind.Absolute, out var frontend))
            errors.Add("App:FrontendUrl must be an absolute URL.");
        else if (frontend.IsLoopback)
            errors.Add("App:FrontendUrl points to localhost (the appsettings.json default); set the real frontend URL.");

        var origins = (configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [])
            .Where(o => !string.IsNullOrWhiteSpace(o))
            .ToArray();
        if (origins.Length == 0)
            errors.Add("Cors:AllowedOrigins needs at least one origin.");
        else if (origins.Any(IsLoopbackOrigin))
            errors.Add("Cors:AllowedOrigins contains a localhost origin (the appsettings.json default); set the real frontend origins.");

        RequireAll(configuration, errors, "Cloudinary", "CloudName", "ApiKey", "ApiSecret");
        RequireAll(configuration, errors, "Smtp", "Host", "FromAddress");
        if (!string.IsNullOrWhiteSpace(configuration["Smtp:UserName"]) && string.IsNullOrWhiteSpace(configuration["Smtp:Password"]))
            errors.Add("Smtp:Password is missing (Smtp:UserName is set).");

        Optional(configuration, errors, warnings, "Authentication:Google", "Google sign-in", "ClientId", "ClientSecret");
        Optional(configuration, errors, warnings, "Authentication:GitHub", "GitHub sign-in", "ClientId", "ClientSecret");

        if (string.IsNullOrWhiteSpace(configuration["Seq:ServerUrl"]) && !string.IsNullOrWhiteSpace(configuration["Seq:ApiKey"]))
            warnings.Add("Seq:ApiKey is set but Seq:ServerUrl is not; logs go to the console only.");

        return new SecretsValidationResult(errors, warnings);
    }

    private static bool IsPlaceholder(string value) =>
        value.StartsWith("change-me", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("changeme", StringComparison.OrdinalIgnoreCase);

    private static bool IsLoopbackOrigin(string origin) =>
        origin.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
        (Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.IsLoopback);

    private static void RequireAll(IConfiguration configuration, List<string> errors, string section, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (string.IsNullOrWhiteSpace(configuration[$"{section}:{key}"]))
                errors.Add($"{section}:{key} is missing.");
        }
    }

    private static void Optional(
        IConfiguration configuration, List<string> errors, List<string> warnings, string section, string feature, params string[] keys)
    {
        var missing = keys.Where(k => string.IsNullOrWhiteSpace(configuration[$"{section}:{k}"])).ToArray();
        if (missing.Length == keys.Length)
            warnings.Add($"{feature} is off ({section} is not configured).");
        else if (missing.Length > 0)
            errors.AddRange(missing.Select(k => $"{section}:{k} is missing ({feature} is partly configured)."));
    }
}
