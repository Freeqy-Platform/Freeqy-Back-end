using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Freeqy.Infrastructure.Persistence;

public static class DatabaseInitializer
{
    /// <summary>
    /// Optionally applies migrations (Database:MigrateOnStartup), then makes sure every platform role exists
    /// and, if Database:SeedAdmin:Email/Password are set, that an admin account exists.
    /// </summary>
    public static async Task InitializeDatabaseAsync(this IServiceProvider services, IConfiguration configuration)
    {
        using var scope = services.CreateScope();
        var provider = scope.ServiceProvider;
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(DatabaseInitializer));

        if (configuration.GetValue<bool>("Database:MigrateOnStartup"))
        {
            logger.LogInformation("Applying database migrations");
            await provider.GetRequiredService<ApplicationDbContext>().Database.MigrateAsync();
        }

        var roleManager = provider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        foreach (var role in Roles.All)
        {
            if (!await roleManager.RoleExistsAsync(role))
                await roleManager.CreateAsync(new IdentityRole<Guid>(role) { Id = Guid.CreateVersion7() });
        }

        var adminEmail = configuration["Database:SeedAdmin:Email"];
        var adminPassword = configuration["Database:SeedAdmin:Password"];
        if (string.IsNullOrWhiteSpace(adminEmail) || string.IsNullOrWhiteSpace(adminPassword))
            return;

        var userManager = provider.GetRequiredService<UserManager<User>>();
        if (await userManager.FindByEmailAsync(adminEmail) is not null)
            return;

        var admin = User.Create(adminEmail, "admin", "Freeqy", "Admin", emailConfirmed: true);
        var created = await userManager.CreateAsync(admin, adminPassword);
        if (!created.Succeeded)
        {
            logger.LogError("Could not seed admin: {Errors}", string.Join(", ", created.Errors.Select(e => e.Code)));
            return;
        }

        await userManager.AddToRolesAsync(admin, [Roles.Admin, Roles.User]);
        logger.LogInformation("Seeded admin account {Email}", adminEmail);
    }
}
