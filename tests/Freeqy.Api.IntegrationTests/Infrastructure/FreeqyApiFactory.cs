using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Images;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Infrastructure.Email;
using Freeqy.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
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
    private const string FullTextImageTag = "freeqy-mssql-fts:2022";

    private MsSqlContainer? _database;

    public CapturingEmailSender Emails { get; } = new();

    public async Task InitializeAsync()
    {
        // Reuse the pre-built image if present (BuildKit cache from `docker build` / previous runs);
        // otherwise build it once from docker/mssql-fts/Dockerfile so `dotnet test` works out of the box.
        if (await HasLocalImageAsync(FullTextImageTag))
        {
            _database = new MsSqlBuilder(FullTextImageTag).Build();
        }
        else
        {
            var image = new ImageFromDockerfileBuilder()
                .WithDockerfileDirectory(CommonDirectoryPath.GetSolutionDirectory(), "docker/mssql-fts")
                .WithDockerfile("Dockerfile")
                .WithName(FullTextImageTag)
                .WithDeleteIfExists(false)
                .WithCleanUp(false)
                .Build();
            await image.CreateAsync();
            _database = new MsSqlBuilder(image).Build();
        }

        await _database.StartAsync();
    }

    private static async Task<bool> HasLocalImageAsync(string tag)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("docker", $"image inspect {tag}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (process is null)
                return false;

            await process.WaitForExitAsync();
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        if (_database is not null)
            await _database.DisposeAsync();
    }

    /// <summary>
    /// Waits until SQL Server's background Full-Text crawl finishes indexing recent writes on Projects, Teams and Openings.
    /// </summary>
    public async Task WaitForFullTextAsync(TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        while (DateTime.UtcNow < deadline)
        {
            var pending = await db.Database
                .SqlQueryRaw<int>(
                    """
                    SELECT CAST(
                        ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Projects'), 'TableFulltextPendingChanges') AS int), 0) +
                        ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Teams'), 'TableFulltextPendingChanges') AS int), 0) +
                        ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Openings'), 'TableFulltextPendingChanges') AS int), 0) +
                        CASE WHEN ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Projects'), 'TableFulltextPopulateStatus') AS int), 0) IN (1, 2, 3, 4) THEN 1 ELSE 0 END +
                        CASE WHEN ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Teams'), 'TableFulltextPopulateStatus') AS int), 0) IN (1, 2, 3, 4) THEN 1 ELSE 0 END +
                        CASE WHEN ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Openings'), 'TableFulltextPopulateStatus') AS int), 0) IN (1, 2, 3, 4) THEN 1 ELSE 0 END
                    AS int) AS [Value]
                    """)
                .SingleAsync();

            if (pending == 0)
                return;

            await Task.Delay(100);
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        var connectionString = new SqlConnectionStringBuilder(_database!.GetConnectionString())
        {
            InitialCatalog = "FreeqyTest"
        }.ConnectionString;

        builder.UseSetting("ConnectionStrings:Database", connectionString);
        builder.UseSetting("Database:MigrateOnStartup", "true");
        builder.UseSetting("Jwt:Key", "integration-tests-signing-key-0123456789abcdef");
        builder.UseSetting("App:FrontendUrl", "http://frontend.test");
        builder.UseSetting("RateLimiting:Authentication:PermitLimit", "10000");
        builder.UseSetting("RateLimiting:Global:PermitLimit", "10000");
        foreach (var policy in new[] { "Reports", "Messages", "DirectConversations", "Uploads", "Invitations", "PublicSearch" })
            builder.UseSetting($"RateLimiting:{policy}:PermitLimit", "10000");
        builder.UseSetting("Database:SeedAdmin:Email", AdminEmail);
        builder.UseSetting("Database:SeedAdmin:Password", AdminPassword);
        // Tests run the cleanup themselves, so the job can't delete rows a test is looking at
        builder.UseSetting("Notifications:CleanupEnabled", "false");
        builder.UseSetting("Authentication:DeletedAccountCacheSeconds", "0");
        builder.UseSetting("Meetings:RemindersEnabled", "false");
        builder.UseSetting("Tasks:RemindersEnabled", "false");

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

/// <summary>
/// Stands in for Cloudinary: keeps uploads in memory so tests can check what was stored and deleted. Private files get
/// "raw:" keys (like Cloudinary's) and fake signed links that carry the key.
/// </summary>
public sealed class InMemoryFileStorage : IFileStorage
{
    public const string DownloadBase = "https://files.test/download/";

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

    public async Task<string> UploadPrivateFileAsync(FileUpload file, string fileName, string folder, CancellationToken cancellationToken = default)
    {
        using var buffer = new MemoryStream();
        await file.Content.CopyToAsync(buffer, cancellationToken);

        var key = $"raw:{folder}/{Guid.NewGuid():N}{Path.GetExtension(fileName)}";
        _files[key] = buffer.ToArray();
        return key;
    }

    public string GetDownloadUrl(string key, string fileName, DateTimeOffset expiresAt) =>
        $"{DownloadBase}{Uri.EscapeDataString(key)}?name={Uri.EscapeDataString(fileName)}&expires={expiresAt.ToUnixTimeSeconds()}";

    /// <summary>The key a download link from <see cref="GetDownloadUrl"/> points at.</summary>
    public static string KeyOf(string downloadUrl) =>
        Uri.UnescapeDataString(downloadUrl[DownloadBase.Length..downloadUrl.IndexOf('?')]);

    public bool Exists(string key) => _files.ContainsKey(key);

    /// <summary>Stored files right now. Tests in the collection run one at a time, so before/after counts are reliable.</summary>
    public int Count => _files.Count;

    public byte[] Read(string key) => _files[key];
}

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<FreeqyApiFactory>
{
    public const string Name = "api";
}

public sealed record SentEmail(string To, string Subject, string Html, string? Text = null)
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

    public Task SendAsync(string to, string subject, string htmlBody, string? textBody, CancellationToken cancellationToken)
    {
        _sent.Enqueue(new SentEmail(to, subject, htmlBody, textBody));
        return Task.CompletedTask;
    }

    public Task SendAsync(string to, string subject, string htmlBody, CancellationToken cancellationToken)
    {
        _sent.Enqueue(new SentEmail(to, subject, htmlBody));
        return Task.CompletedTask;
    }

    public SentEmail Last(string to, string subjectContains) =>
        _sent.Reverse().First(e => e.To == to && e.Subject.Contains(subjectContains, StringComparison.OrdinalIgnoreCase));

    public int CountTo(string to) => _sent.Count(e => e.To == to);
}
