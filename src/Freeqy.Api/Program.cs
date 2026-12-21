using Freeqy.Api.Hubs;
using Freeqy.Api.Infrastructure;
using Freeqy.Application;
using Freeqy.Infrastructure;
using Freeqy.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

// Fails fast in Production with the list of missing secrets, before anything tries to use them
var secrets = builder.ValidateProductionSecrets();

builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);
builder.AddFreeqyLogging();
builder.AddFreeqyTelemetry();

builder.Services
    .AddApplication()
    .AddInfrastructure(builder.Configuration, builder.Environment)
    .AddPresentation(builder.Configuration)
    .AddFreeqyPlatform(builder.Configuration);

var app = builder.Build();

foreach (var warning in secrets.Warnings)
    app.Logger.LogWarning("Configuration: {Warning}", warning);

await app.Services.InitializeDatabaseAsync(app.Configuration);

// Forwarded headers first: everything after (logs, HTTPS redirection, rate limits) sees the real client IP and scheme
app.UseFreeqyPlatform();
// HSTS before the exception handler, so 500 responses (whose headers it clears) still carry it
if (app.Environment.IsProduction())
    app.UseHsts();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseFreeqyRequestLogging();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

if (app.Environment.IsProduction())
{
    // Health probes often come over plain HTTP from inside the network: never redirect them
    app.UseWhen(context => !context.Request.Path.StartsWithSegments("/health"), branch => branch.UseHttpsRedirection());
}

app.UseCors();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

app.MapControllers();
app.MapHub<ChatHub>("/hubs/chat");
app.MapHub<NotificationsHub>("/hubs/notifications");
app.MapHub<BoardHub>("/hubs/board");
app.MapFreeqyHealthChecks();

app.Run();

// Exposed for WebApplicationFactory in the integration tests
public partial class Program;
