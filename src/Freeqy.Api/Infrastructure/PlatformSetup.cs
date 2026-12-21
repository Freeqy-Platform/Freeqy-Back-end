using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;

namespace Freeqy.Api.Infrastructure;

/// <summary>
/// Hosting concerns that sit around the application: logging, tracing and metrics, proxy headers, security headers,
/// correlation ids, health endpoints and the Production secrets check.
/// </summary>
public static class PlatformSetup
{
    public const string ServiceName = "freeqy-api";

    /// <summary>Production only: stops startup with every missing or broken setting listed.</summary>
    public static SecretsValidationResult ValidateProductionSecrets(this WebApplicationBuilder builder)
    {
        if (!builder.Environment.IsProduction())
            return new SecretsValidationResult([], []);

        var result = ProductionSecretsValidator.Validate(builder.Configuration);
        if (!result.IsValid)
        {
            throw new InvalidOperationException(
                "The API can't start in Production because these settings are missing or invalid " +
                "(set them as environment variables, e.g. Jwt__Key):" + Environment.NewLine +
                string.Join(Environment.NewLine, result.Errors.Select(e => " - " + e)));
        }

        return result;
    }

    /// <summary>Serilog to the console, plus Seq when <c>Seq:ServerUrl</c> is set (<c>Seq:ApiKey</c> optional).</summary>
    public static WebApplicationBuilder AddFreeqyLogging(this WebApplicationBuilder builder)
    {
        builder.Host.UseSerilog((context, logger) =>
        {
            logger
                .ReadFrom.Configuration(context.Configuration)
                .Enrich.FromLogContext()
                .Enrich.WithProperty("Application", ServiceName)
                .WriteTo.Console();

            var seqUrl = context.Configuration["Seq:ServerUrl"];
            if (!string.IsNullOrWhiteSpace(seqUrl))
            {
                var apiKey = context.Configuration["Seq:ApiKey"];
                logger.WriteTo.Seq(seqUrl, apiKey: string.IsNullOrWhiteSpace(apiKey) ? null : apiKey);
            }
        });

        return builder;
    }

    /// <summary>
    /// Traces (ASP.NET Core, HttpClient, SQL Server) and metrics (ASP.NET Core, HttpClient, .NET runtime). Exported over
    /// OTLP only when <c>OpenTelemetry:OtlpEndpoint</c> or the standard <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set.
    /// </summary>
    public static WebApplicationBuilder AddFreeqyTelemetry(this WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString();

        var telemetry = builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(ServiceName, serviceVersion: version)
                .AddAttributes([new("deployment.environment.name", builder.Environment.EnvironmentName)]))
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation(options =>
                    options.Filter = context => !context.Request.Path.StartsWithSegments("/health"))
                .AddHttpClientInstrumentation()
                .AddSqlClientInstrumentation())
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation());

        var endpoint = configuration["OpenTelemetry:OtlpEndpoint"];
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            var protocol = string.Equals(configuration["OpenTelemetry:OtlpProtocol"], "http/protobuf", StringComparison.OrdinalIgnoreCase)
                ? OtlpExportProtocol.HttpProtobuf
                : OtlpExportProtocol.Grpc;
            telemetry.UseOtlpExporter(protocol, new Uri(endpoint));
        }
        else if (!string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            // Reads OTEL_EXPORTER_OTLP_ENDPOINT / _PROTOCOL / _HEADERS itself
            telemetry.UseOtlpExporter();
        }

        return builder;
    }

    /// <summary>
    /// X-Forwarded-For/Proto from the reverse proxy that terminates TLS. Only proxies listed in
    /// <c>ForwardedHeaders:KnownProxies</c> (IPs) or <c>ForwardedHeaders:KnownNetworks</c> (CIDR) are trusted; loopback
    /// is trusted by default. <c>ForwardedHeaders:TrustAll</c> trusts any sender and is only for a container network
    /// that nothing else can reach.
    /// HSTS (Production only, see Program) is one year with includeSubDomains.
    /// </summary>
    public static IServiceCollection AddFreeqyPlatform(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddHsts(options =>
        {
            options.MaxAge = TimeSpan.FromDays(365);
            options.IncludeSubDomains = true;
        });

        var section = configuration.GetSection("ForwardedHeaders");

        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

            if (section.GetValue("TrustAll", false))
            {
                options.KnownIPNetworks.Clear();
                options.KnownProxies.Clear();
                return;
            }

            foreach (var proxy in section.GetSection("KnownProxies").Get<string[]>() ?? [])
            {
                if (!IPAddress.TryParse(proxy, out var address))
                    throw new InvalidOperationException($"ForwardedHeaders:KnownProxies has an invalid IP address '{proxy}'.");
                options.KnownProxies.Add(address);
            }

            foreach (var network in section.GetSection("KnownNetworks").Get<string[]>() ?? [])
            {
                if (!System.Net.IPNetwork.TryParse(network, out var parsed))
                    throw new InvalidOperationException($"ForwardedHeaders:KnownNetworks has an invalid CIDR range '{network}'.");
                options.KnownIPNetworks.Add(parsed);
            }
        });

        return services;
    }

    /// <summary>Runs first: proxy headers (so rate limits see the real IP), correlation id, security headers.</summary>
    public static WebApplication UseFreeqyPlatform(this WebApplication app)
    {
        app.UseForwardedHeaders();
        app.UseMiddleware<CorrelationIdMiddleware>();
        app.UseMiddleware<SecurityHeadersMiddleware>();
        return app;
    }

    /// <summary>One line per request; health probes only at Verbose so they don't flood the log.</summary>
    public static WebApplication UseFreeqyRequestLogging(this WebApplication app)
    {
        app.UseSerilogRequestLogging(options =>
        {
            options.GetLevel = (context, _, exception) =>
                exception is not null || context.Response.StatusCode >= 500 ? LogEventLevel.Error
                : context.Request.Path.StartsWithSegments("/health") ? LogEventLevel.Verbose
                : LogEventLevel.Information;
            options.EnrichDiagnosticContext = (diagnostics, context) =>
            {
                diagnostics.Set("ClientIp", context.Connection.RemoteIpAddress?.ToString());
                if (context.User.FindFirst("sub")?.Value is { } userId)
                    diagnostics.Set("UserId", userId);
            };
        });
        return app;
    }

    /// <summary><c>/health</c>: liveness, no dependencies. <c>/health/ready</c>: checks tagged "ready" (the database).</summary>
    public static WebApplication MapFreeqyHealthChecks(this WebApplication app)
    {
        app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false })
            .AllowAnonymous()
            .DisableRateLimiting();

        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") })
            .AllowAnonymous()
            .DisableRateLimiting();

        return app;
    }
}
