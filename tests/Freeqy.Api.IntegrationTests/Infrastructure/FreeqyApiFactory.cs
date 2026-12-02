using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Freeqy.Infrastructure.Email;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.MsSql;

namespace Freeqy.Api.IntegrationTests.Infrastructure;

/// <summary>
/// Runs the real API against a throwaway SQL Server container. Emails are captured instead of sent.
/// One instance (and one database) is shared by every test class in the collection.
/// </summary>
public sealed class FreeqyApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly MsSqlContainer _database = new MsSqlBuilder()
        .WithImage("mcr.microsoft.com/mssql/server:2022-latest")
        .Build();

    public CapturingEmailSender Emails { get; } = new();

    public async Task InitializeAsync() => await _database.StartAsync();

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _database.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        builder.UseSetting("ConnectionStrings:Database", _database.GetConnectionString());
        builder.UseSetting("Database:MigrateOnStartup", "true");
        builder.UseSetting("Jwt:Key", "integration-tests-signing-key-0123456789abcdef");
        builder.UseSetting("App:FrontendUrl", "http://frontend.test");
        builder.UseSetting("RateLimiting:Authentication:PermitLimit", "10000");
        builder.UseSetting("RateLimiting:Global:PermitLimit", "10000");

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IEmailSender>();
            services.AddSingleton<IEmailSender>(Emails);
        });
    }
}

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<FreeqyApiFactory>
{
    public const string Name = "api";
}

public sealed record SentEmail(string To, string Subject, string Html)
{
    /// <summary>Reads userId and code back out of the link in the email body.</summary>
    public (Guid UserId, string Code) ReadLink()
    {
        var match = Regex.Match(WebUtility.HtmlDecode(Html), @"userId=([0-9a-fA-F-]{36})&code=([^""&\s<]+)");
        if (!match.Success)
            throw new InvalidOperationException($"No link found in email '{Subject}'.");

        return (Guid.Parse(match.Groups[1].Value), Uri.UnescapeDataString(match.Groups[2].Value));
    }
}

public sealed class CapturingEmailSender : IEmailSender
{
    private readonly ConcurrentQueue<SentEmail> _sent = new();

    public Task SendAsync(string to, string subject, string htmlBody, CancellationToken cancellationToken)
    {
        _sent.Enqueue(new SentEmail(to, subject, htmlBody));
        return Task.CompletedTask;
    }

    public SentEmail Last(string to, string subjectContains) =>
        _sent.Reverse().First(e => e.To == to && e.Subject.Contains(subjectContains, StringComparison.OrdinalIgnoreCase));

    public int CountTo(string to) => _sent.Count(e => e.To == to);
}
