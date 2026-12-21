using Freeqy.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Infrastructure.Authentication;

/// <summary>
/// Rejects access tokens of accounts that were deleted after the token was issued (tokens live up to their expiry, and
/// a user waiting for deletion may be signed in when the job runs). The answer is cached per user for
/// <c>Authentication:DeletedAccountCacheSeconds</c> (default 60; 0 turns the cache off), so this costs at most one small
/// query per user per minute.
/// </summary>
internal static class DeletedAccountTokenCheck
{
    private const int DefaultCacheSeconds = 60;

    public static async Task ValidateAsync(TokenValidatedContext context)
    {
        var subject = context.Principal?.FindFirst(FreeqyClaims.UserId)?.Value;
        if (!Guid.TryParse(subject, out var userId))
            return;

        var services = context.HttpContext.RequestServices;
        var seconds = services.GetRequiredService<IConfiguration>().GetValue("Authentication:DeletedAccountCacheSeconds", DefaultCacheSeconds);

        Task<bool> IsDeletedAsync() =>
            services.GetRequiredService<ApplicationDbContext>().Users.AsNoTracking()
                .AnyAsync(u => u.Id == userId && u.AccountDeletedAt != null, context.HttpContext.RequestAborted);

        var deleted = seconds <= 0
            ? await IsDeletedAsync()
            : await services.GetRequiredService<IMemoryCache>().GetOrCreateAsync($"account-deleted:{userId}", entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(seconds);
                return IsDeletedAsync();
            });

        if (deleted)
            context.Fail("The account was deleted.");
    }
}
