using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Freeqy.Api.Hubs;
using Freeqy.Application.Features.Kanban;
using Freeqy.Application.Behaviors;
using Freeqy.Application.Features.Messaging;
using Freeqy.Application.Features.Notifications;
using Microsoft.AspNetCore.SignalR;
using Microsoft.OpenApi;

namespace Freeqy.Api.Infrastructure;

public static class RateLimitPolicies
{
    public const string Authentication = "authentication";
    public const string Api = "api";

    /// <summary>POST reports: 10 an hour per user.</summary>
    public const string Reports = "reports";

    /// <summary>Sending messages (text or files): 30 a minute per user.</summary>
    public const string Messages = "messages";

    /// <summary>Starting a DM: 20 an hour per user.</summary>
    public const string DirectConversations = "direct-conversations";

    /// <summary>File and image uploads: 30 an hour per user.</summary>
    public const string Uploads = "uploads";

    /// <summary>Team, project and supervisor invitations, join requests and endorsements: 30 an hour per user.</summary>
    public const string Invitations = "invitations";

    /// <summary>Anonymous browsing and search: 60 a minute per IP. No extra limit once signed in.</summary>
    public const string PublicSearch = "public-search";
}

public static class PresentationSetup
{
    public static IServiceCollection AddPresentation(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddMediator(options =>
        {
            options.ServiceLifetime = ServiceLifetime.Scoped;
            options.Assemblies = [typeof(Freeqy.Application.DependencyInjection), typeof(Freeqy.Domain.Common.Result)];
            options.PipelineBehaviors = [typeof(LoggingBehavior<,>), typeof(ValidationBehavior<,>)];
        });

        // Enums travel as their names ("Available", "GitHub"), which keeps the contract readable and stable
        services.AddControllers()
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        services.AddProblemDetails(options =>
            options.CustomizeProblemDetails = ctx =>
                ctx.ProblemDetails.Extensions["traceId"] = ctx.HttpContext.TraceIdentifier);
        services.AddExceptionHandler<GlobalExceptionHandler>();
        services.AddMemoryCache();

        services.AddSignalR()
            .AddJsonProtocol(options => options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        services.AddSingleton<IUserIdProvider, SubClaimUserIdProvider>();
        services.AddSingleton<ChatConnections>();
        services.AddScoped<IChatNotifier, SignalRChatNotifier>();
        services.AddScoped<INotificationPusher, SignalRNotificationPusher>();
        services.AddSingleton<BoardConnections>();
        services.AddScoped<IBoardNotifier, SignalRBoardNotifier>();

        var allowedOrigins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        services.AddCors(options => options.AddDefaultPolicy(policy => policy
            .WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials()));

        services.AddFreeqyRateLimiting(configuration);
        services.AddFreeqySwagger();

        return services;
    }

    private static void AddFreeqyRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("RateLimiting");

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = WriteTooManyRequestsAsync;

            // Auth endpoints are limited per IP: they are anonymous and the main brute-force target
            options.AddPolicy(RateLimitPolicies.Authentication, context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    ClientIp(context),
                    _ => Window(section, "Authentication", 10, 60)));

            // Per signed-in user (per IP when anonymous); each one stacks on the global limit
            AddPerUserPolicy(options, section, RateLimitPolicies.Reports, "Reports", 10, 3600);
            AddPerUserPolicy(options, section, RateLimitPolicies.Messages, "Messages", 30, 60);
            AddPerUserPolicy(options, section, RateLimitPolicies.DirectConversations, "DirectConversations", 20, 3600);
            AddPerUserPolicy(options, section, RateLimitPolicies.Uploads, "Uploads", 30, 3600);
            AddPerUserPolicy(options, section, RateLimitPolicies.Invitations, "Invitations", 30, 3600);

            // Anonymous browsing and search, per IP. Signed-in users only have the global limit
            options.AddPolicy(RateLimitPolicies.PublicSearch, context =>
                context.User.FindFirstValue("sub") is not null
                    ? RateLimitPartition.GetNoLimiter("signed-in")
                    : RateLimitPartition.GetFixedWindowLimiter(ClientIp(context), _ => Window(section, "PublicSearch", 60, 60)));

            // Everything else: per user when signed in, per IP otherwise
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    UserOrIp(context),
                    _ => Window(section, "Global", 120, 60)));
        });
    }

    private static void AddPerUserPolicy(
        RateLimiterOptions options, IConfiguration section, string policy, string name, int permitLimit, int windowSeconds) =>
        options.AddPolicy(policy, context =>
            RateLimitPartition.GetFixedWindowLimiter(UserOrIp(context), _ => Window(section, name, permitLimit, windowSeconds)));

    private static FixedWindowRateLimiterOptions Window(IConfiguration section, string name, int permitLimit, int windowSeconds) =>
        new()
        {
            PermitLimit = section.GetValue($"{name}:PermitLimit", permitLimit),
            Window = TimeSpan.FromSeconds(section.GetValue($"{name}:WindowSeconds", windowSeconds)),
            QueueLimit = 0
        };

    private static string ClientIp(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private static string UserOrIp(HttpContext context) =>
        context.User.FindFirstValue("sub") is { } userId ? $"user:{userId}" : $"ip:{ClientIp(context)}";

    /// <summary>429 with Retry-After (seconds) and a ProblemDetails body like every other error.</summary>
    private static async ValueTask WriteTooManyRequestsAsync(OnRejectedContext rejected, CancellationToken cancellationToken)
    {
        var http = rejected.HttpContext;
        int? retryAfter = rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait)
            ? (int)Math.Ceiling(wait.TotalSeconds)
            : null;
        if (retryAfter is { } seconds)
            http.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        var problems = http.RequestServices.GetRequiredService<IProblemDetailsService>();
        await problems.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = http,
            ProblemDetails =
            {
                Status = StatusCodes.Status429TooManyRequests,
                Title = "Too many requests",
                Detail = retryAfter is { } s ? $"Too many requests. Try again in {s} seconds." : "Too many requests. Try again later.",
                Type = "https://tools.ietf.org/html/rfc6585#section-4"
            }
        });
    }

    private static void AddFreeqySwagger(this IServiceCollection services)
    {
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v1", new OpenApiInfo { Title = "Freeqy API", Version = "v1" });
            options.CustomSchemaIds(type => type.FullName?.Replace('+', '.'));

            options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                Description = "Paste the access token only, without the 'Bearer' prefix."
            });
            options.AddSecurityRequirement(document => new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference("Bearer", document)] = []
            });

            var xml = Path.Combine(AppContext.BaseDirectory, "Freeqy.Api.xml");
            if (File.Exists(xml))
                options.IncludeXmlComments(xml);
        });
    }
}
