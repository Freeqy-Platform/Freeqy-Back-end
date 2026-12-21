using System.Text;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Email;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Infrastructure.BackgroundJobs;
using Freeqy.Infrastructure.Storage;
using Freeqy.Domain.Users;
using Freeqy.Infrastructure.Authentication;
using Freeqy.Infrastructure.Email;
using Freeqy.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Freeqy.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddHttpContextAccessor();

        services.AddPersistence(configuration);
        services.AddIdentityAndAuthentication(configuration);
        services.AddEmail(configuration, environment);
        services.AddFileStorage(configuration, environment);

        // Tagged "ready": only /health/ready runs it; /health is liveness and touches nothing
        services.AddHealthChecks().AddDbContextCheck<ApplicationDbContext>("database", tags: ["ready"]);

        // Keys in the database: tokens in emails (confirm, reset) stay valid across restarts, deploys and instances
        services.AddDataProtection()
            .SetApplicationName("freeqy")
            .PersistKeysToDbContext<ApplicationDbContext>();
        services.AddMemoryCache();
        services.AddHostedService<NotificationCleanupJob>();
        services.AddHostedService<MeetingReminderJob>();
        services.AddHostedService<TaskReminderJob>();
        services.AddHostedService<AccountDeletionJob>();

        return services;
    }

    private static void AddPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Database")
            ?? throw new InvalidOperationException("Connection string 'Database' is not configured.");

        services.AddScoped<AuditingInterceptor>();
        services.AddScoped<DomainEventsInterceptor>();

        services.AddDbContext<ApplicationDbContext>((sp, options) => options
            .UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure())
            .AddInterceptors(sp.GetRequiredService<AuditingInterceptor>(), sp.GetRequiredService<DomainEventsInterceptor>()));

        services.AddScoped<IApplicationDbContext>(sp => sp.GetRequiredService<ApplicationDbContext>());
        services.AddScoped<IFullTextSearch, SqlServerFullTextSearch>();
    }

    private static void AddIdentityAndAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddIdentityCore<User>(options =>
            {
                options.User.RequireUniqueEmail = true;
                options.SignIn.RequireConfirmedEmail = true;

                options.Password.RequiredLength = 8;
                options.Password.RequireDigit = true;
                options.Password.RequireLowercase = true;
                options.Password.RequireUppercase = true;
                options.Password.RequireNonAlphanumeric = true;

                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            })
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<ApplicationDbContext>()
            .AddSignInManager()
            .AddDefaultTokenProviders();

        services.AddOptions<JwtOptions>()
            .BindConfiguration(JwtOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddSingleton<IJwtProvider, JwtProvider>();
        services.AddScoped<ICurrentUser, CurrentUser>();

        var authentication = services
            .AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer()
            // Short-lived cookie that only carries the OAuth provider's answer back to our callback
            .AddCookie(IdentityConstants.ExternalScheme, options =>
            {
                options.Cookie.Name = "freeqy.external";
                options.ExpireTimeSpan = TimeSpan.FromMinutes(5);
            });

        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<JwtOptions>>((options, jwtOptions) =>
            {
                var jwt = jwtOptions.Value;
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwt.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwt.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.Key)),
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30),
                    NameClaimType = FreeqyClaims.UserName,
                    RoleClaimType = FreeqyClaims.Role
                };

                // Browsers can't send headers on WebSocket requests, so SignalR sends the token
                // in the query string. Only accepted on hub paths.
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        var token = context.Request.Query["access_token"];
                        if (!string.IsNullOrEmpty(token) && context.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                            context.Token = token;
                        return Task.CompletedTask;
                    },
                    OnTokenValidated = DeletedAccountTokenCheck.ValidateAsync
                };
            });

        var google = configuration.GetSection("Authentication:Google");
        if (!string.IsNullOrWhiteSpace(google["ClientId"]) && !string.IsNullOrWhiteSpace(google["ClientSecret"]))
        {
            authentication.AddGoogle(options =>
            {
                options.SignInScheme = IdentityConstants.ExternalScheme;
                options.ClientId = google["ClientId"]!;
                options.ClientSecret = google["ClientSecret"]!;
            });
        }

        var github = configuration.GetSection("Authentication:GitHub");
        if (!string.IsNullOrWhiteSpace(github["ClientId"]) && !string.IsNullOrWhiteSpace(github["ClientSecret"]))
        {
            authentication.AddGitHub(options =>
            {
                options.SignInScheme = IdentityConstants.ExternalScheme;
                options.ClientId = github["ClientId"]!;
                options.ClientSecret = github["ClientSecret"]!;
                options.Scope.Add("user:email");
            });
        }
    }

    private static void AddEmail(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddOptions<AppUrlOptions>()
            .BindConfiguration(AppUrlOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<SmtpOptions>()
            .BindConfiguration(SmtpOptions.SectionName)
            .Validate(o => o.IsConfigured || environment.IsDevelopment() || environment.IsEnvironment("Testing"),
                "Smtp:Host and Smtp:FromAddress are required outside Development.")
            .ValidateOnStart();

        var smtpConfigured = configuration.GetSection(SmtpOptions.SectionName).Get<SmtpOptions>()?.IsConfigured == true;
        if (smtpConfigured)
            services.AddSingleton<IEmailSender, SmtpEmailSender>();
        else
            services.AddSingleton<IEmailSender, LoggingEmailSender>();

        services.AddScoped<IEmailService, EmailService>();
    }

    private static void AddFileStorage(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddOptions<CloudinaryOptions>()
            .BindConfiguration(CloudinaryOptions.SectionName)
            .Validate(o => o.IsConfigured || environment.IsDevelopment() || environment.IsEnvironment("Testing"),
                "Cloudinary:CloudName, Cloudinary:ApiKey and Cloudinary:ApiSecret are required outside Development.")
            .ValidateOnStart();

        var configured = configuration.GetSection(CloudinaryOptions.SectionName).Get<CloudinaryOptions>()?.IsConfigured == true;
        if (configured)
            services.AddSingleton<IFileStorage, CloudinaryFileStorage>();
        else
            services.AddSingleton<IFileStorage, UnconfiguredFileStorage>();
    }
}
