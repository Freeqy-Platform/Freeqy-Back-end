using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Freeqy.Application.Abstractions.Storage;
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
        builder.UseSetting("Database:SeedAdmin:Email", AdminEmail);
        builder.UseSetting("Database:SeedAdmin:Password", AdminPassword);
        // Tests run the cleanup themselves, so the job can't delete rows a test is looking at
        builder.UseSetting("Notifications:CleanupEnabled", "false");
        builder.UseSetting("Meetings:RemindersEnabled", "false");

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IEmailSender>();
            services.AddSingleton<IEmailSender>(Emails);

            services.RemoveAll<IFileStorage>();
            services.AddSingleton<IFileStorage>(Files);
        });
    }

    public const string AdminEmail = "admin@freeqy.test";
    public const string AdminPassword = "Adm1n!Password";

    public InMemoryFileStorage Files { get; } = new();
}

/// <summary>Stands in for Cloudinary: keeps uploads in memory so tests can check what was stored and deleted.</summary>
public sealed class InMemoryFileStorage : IFileStorage
{
    private readonly ConcurrentDictionary<string, byte[]> _files = new();

    public async Task<StoredFile> UploadImageAsync(FileUpload file, string folder, CancellationToken cancellationToken = default)
    {
        using var buffer = new MemoryStream();
        await file.Content.CopyToAsync(buffer, cancellationToken);

        var key = $"{folder}/{Guid.NewGuid():N}";
        _files[key] = buffer.ToArray();
        return new StoredFile(key, $"https://files.test/{key}");
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        _files.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public bool Exists(string key) => _files.ContainsKey(key);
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
