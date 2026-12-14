using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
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

            // Auth endpoints are limited per IP: they are anonymous and the main brute-force target
            options.AddPolicy(RateLimitPolicies.Authentication, context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = section.GetValue("Authentication:PermitLimit", 10),
                        Window = TimeSpan.FromSeconds(section.GetValue("Authentication:WindowSeconds", 60))
                    }));

            // Everything else: per user when signed in, per IP otherwise
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.User.FindFirstValue("sub") ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = section.GetValue("Global:PermitLimit", 120),
                        Window = TimeSpan.FromSeconds(section.GetValue("Global:WindowSeconds", 60))
                    }));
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
