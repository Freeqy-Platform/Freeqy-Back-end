using Freeqy.Application.Abstractions.Data;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Infrastructure.Persistence;

/// <summary>
/// Executes SQL Server Full-Text Search (<c>CONTAINSTABLE</c>) against Projects, Teams and Openings.
/// Title/name matches get a 3x relevance boost over description matches; projects and teams also match via their
/// taking-requests openings, and openings also match via their public host's name/description.
/// While SQL Server's background auto-crawl still has pending changes for rows written in the last few seconds,
/// a guarded LIKE branch keeps brand-new rows immediately discoverable.
/// </summary>
internal sealed class SqlServerFullTextSearch(ApplicationDbContext db) : IFullTextSearch
{
    private static readonly TimeSpan CrawlLagWindow = TimeSpan.FromSeconds(10);

    public IQueryable<FullTextHit> SearchProjects(string searchTerm, DateTime now)
    {
        var condition = FullTextQuery.BuildContainsCondition(searchTerm);
        if (condition is null)
            return Empty();

        var likePattern = $"%{FullTextQuery.EscapeLike(searchTerm)}%";
        var crawlCutoff = now - CrawlLagWindow;

        return db.Database.SqlQuery<FullTextHit>(
            $"""
            SELECT h.[Id], CAST(SUM(h.[Rank]) AS int) AS [Rank]
            FROM (
                SELECT p.[Id], CAST(ft.[RANK] AS int) AS [Rank]
                FROM [dbo].[Projects] AS p
                INNER JOIN CONTAINSTABLE([dbo].[Projects], ([Name], [Description]), {condition}) AS ft
                    ON p.[Id] = ft.[KEY]
                WHERE p.[DeletedAt] IS NULL
                UNION ALL
                SELECT p.[Id], CAST(ft.[RANK] * 3 AS int) AS [Rank]
                FROM [dbo].[Projects] AS p
                INNER JOIN CONTAINSTABLE([dbo].[Projects], [Name], {condition}) AS ft
                    ON p.[Id] = ft.[KEY]
                WHERE p.[DeletedAt] IS NULL
                UNION ALL
                SELECT o.[ProjectId] AS [Id], CAST(ft.[RANK] AS int) AS [Rank]
                FROM [dbo].[Openings] AS o
                INNER JOIN CONTAINSTABLE([dbo].[Openings], ([Title], [Description]), {condition}) AS ft
                    ON o.[Id] = ft.[KEY]
                INNER JOIN [dbo].[Projects] AS p
                    ON p.[Id] = o.[ProjectId] AND p.[DeletedAt] IS NULL AND p.[Status] <> N'Archived'
                WHERE o.[ProjectId] IS NOT NULL
                  AND o.[Status] = N'Open'
                  AND (o.[ClosesAt] IS NULL OR o.[ClosesAt] > {now})
                UNION ALL
                SELECT p.[Id], 1 AS [Rank]
                FROM [dbo].[Projects] AS p
                WHERE p.[DeletedAt] IS NULL
                  AND COALESCE(p.[UpdatedAt], p.[CreatedAt]) >= {crawlCutoff}
                  AND (
                      ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Projects'), 'TableFulltextPendingChanges') AS int), 0) > 0
                      OR ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Projects'), 'TableFulltextPopulateStatus') AS int), 0) IN (1, 2, 3, 4)
                  )
                  AND (p.[Name] LIKE {likePattern} ESCAPE N'\' OR p.[Description] LIKE {likePattern} ESCAPE N'\')
                UNION ALL
                SELECT o.[ProjectId] AS [Id], 1 AS [Rank]
                FROM [dbo].[Openings] AS o
                INNER JOIN [dbo].[Projects] AS p
                    ON p.[Id] = o.[ProjectId] AND p.[DeletedAt] IS NULL AND p.[Status] <> N'Archived'
                WHERE o.[ProjectId] IS NOT NULL
                  AND o.[Status] = N'Open'
                  AND (o.[ClosesAt] IS NULL OR o.[ClosesAt] > {now})
                  AND COALESCE(o.[UpdatedAt], o.[CreatedAt]) >= {crawlCutoff}
                  AND (
                      ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Openings'), 'TableFulltextPendingChanges') AS int), 0) > 0
                      OR ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Openings'), 'TableFulltextPopulateStatus') AS int), 0) IN (1, 2, 3, 4)
                  )
                  AND (o.[Title] LIKE {likePattern} ESCAPE N'\' OR o.[Description] LIKE {likePattern} ESCAPE N'\')
            ) AS h
            GROUP BY h.[Id]
            """);
    }

    public IQueryable<FullTextHit> SearchTeams(string searchTerm, DateTime now)
    {
        var condition = FullTextQuery.BuildContainsCondition(searchTerm);
        if (condition is null)
            return Empty();

        var likePattern = $"%{FullTextQuery.EscapeLike(searchTerm)}%";
        var crawlCutoff = now - CrawlLagWindow;

        return db.Database.SqlQuery<FullTextHit>(
            $"""
            SELECT h.[Id], CAST(SUM(h.[Rank]) AS int) AS [Rank]
            FROM (
                SELECT t.[Id], CAST(ft.[RANK] AS int) AS [Rank]
                FROM [dbo].[Teams] AS t
                INNER JOIN CONTAINSTABLE([dbo].[Teams], ([Name], [Description]), {condition}) AS ft
                    ON t.[Id] = ft.[KEY]
                WHERE t.[DeletedAt] IS NULL
                UNION ALL
                SELECT t.[Id], CAST(ft.[RANK] * 3 AS int) AS [Rank]
                FROM [dbo].[Teams] AS t
                INNER JOIN CONTAINSTABLE([dbo].[Teams], [Name], {condition}) AS ft
                    ON t.[Id] = ft.[KEY]
                WHERE t.[DeletedAt] IS NULL
                UNION ALL
                SELECT o.[TeamId] AS [Id], CAST(ft.[RANK] AS int) AS [Rank]
                FROM [dbo].[Openings] AS o
                INNER JOIN CONTAINSTABLE([dbo].[Openings], ([Title], [Description]), {condition}) AS ft
                    ON o.[Id] = ft.[KEY]
                INNER JOIN [dbo].[Teams] AS t
                    ON t.[Id] = o.[TeamId] AND t.[DeletedAt] IS NULL
                WHERE o.[TeamId] IS NOT NULL
                  AND o.[Status] = N'Open'
                  AND (o.[ClosesAt] IS NULL OR o.[ClosesAt] > {now})
                UNION ALL
                SELECT t.[Id], 1 AS [Rank]
                FROM [dbo].[Teams] AS t
                WHERE t.[DeletedAt] IS NULL
                  AND COALESCE(t.[UpdatedAt], t.[CreatedAt]) >= {crawlCutoff}
                  AND (
                      ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Teams'), 'TableFulltextPendingChanges') AS int), 0) > 0
                      OR ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Teams'), 'TableFulltextPopulateStatus') AS int), 0) IN (1, 2, 3, 4)
                  )
                  AND (t.[Name] LIKE {likePattern} ESCAPE N'\' OR t.[Description] LIKE {likePattern} ESCAPE N'\')
                UNION ALL
                SELECT o.[TeamId] AS [Id], 1 AS [Rank]
                FROM [dbo].[Openings] AS o
                INNER JOIN [dbo].[Teams] AS t
                    ON t.[Id] = o.[TeamId] AND t.[DeletedAt] IS NULL
                WHERE o.[TeamId] IS NOT NULL
                  AND o.[Status] = N'Open'
                  AND (o.[ClosesAt] IS NULL OR o.[ClosesAt] > {now})
                  AND COALESCE(o.[UpdatedAt], o.[CreatedAt]) >= {crawlCutoff}
                  AND (
                      ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Openings'), 'TableFulltextPendingChanges') AS int), 0) > 0
                      OR ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Openings'), 'TableFulltextPopulateStatus') AS int), 0) IN (1, 2, 3, 4)
                  )
                  AND (o.[Title] LIKE {likePattern} ESCAPE N'\' OR o.[Description] LIKE {likePattern} ESCAPE N'\')
            ) AS h
            GROUP BY h.[Id]
            """);
    }

    public IQueryable<FullTextHit> SearchOpenings(string searchTerm, DateTime now)
    {
        var condition = FullTextQuery.BuildContainsCondition(searchTerm);
        if (condition is null)
            return Empty();

        var likePattern = $"%{FullTextQuery.EscapeLike(searchTerm)}%";
        var crawlCutoff = now - CrawlLagWindow;

        return db.Database.SqlQuery<FullTextHit>(
            $"""
            SELECT h.[Id], CAST(SUM(h.[Rank]) AS int) AS [Rank]
            FROM (
                SELECT o.[Id], CAST(ft.[RANK] AS int) AS [Rank]
                FROM [dbo].[Openings] AS o
                INNER JOIN CONTAINSTABLE([dbo].[Openings], ([Title], [Description]), {condition}) AS ft
                    ON o.[Id] = ft.[KEY]
                UNION ALL
                SELECT o.[Id], CAST(ft.[RANK] * 3 AS int) AS [Rank]
                FROM [dbo].[Openings] AS o
                INNER JOIN CONTAINSTABLE([dbo].[Openings], [Title], {condition}) AS ft
                    ON o.[Id] = ft.[KEY]
                UNION ALL
                SELECT o.[Id], CAST(ft.[RANK] AS int) AS [Rank]
                FROM [dbo].[Openings] AS o
                INNER JOIN [dbo].[Projects] AS p ON p.[Id] = o.[ProjectId] AND p.[DeletedAt] IS NULL
                INNER JOIN CONTAINSTABLE([dbo].[Projects], ([Name], [Description]), {condition}) AS ft
                    ON p.[Id] = ft.[KEY]
                UNION ALL
                SELECT o.[Id], CAST(ft.[RANK] AS int) AS [Rank]
                FROM [dbo].[Openings] AS o
                INNER JOIN [dbo].[Teams] AS t ON t.[Id] = o.[TeamId] AND t.[DeletedAt] IS NULL
                INNER JOIN CONTAINSTABLE([dbo].[Teams], ([Name], [Description]), {condition}) AS ft
                    ON t.[Id] = ft.[KEY]
                UNION ALL
                SELECT o.[Id], 1 AS [Rank]
                FROM [dbo].[Openings] AS o
                WHERE COALESCE(o.[UpdatedAt], o.[CreatedAt]) >= {crawlCutoff}
                  AND (
                      ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Openings'), 'TableFulltextPendingChanges') AS int), 0) > 0
                      OR ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Openings'), 'TableFulltextPopulateStatus') AS int), 0) IN (1, 2, 3, 4)
                  )
                  AND (o.[Title] LIKE {likePattern} ESCAPE N'\' OR o.[Description] LIKE {likePattern} ESCAPE N'\')
                UNION ALL
                SELECT o.[Id], 1 AS [Rank]
                FROM [dbo].[Openings] AS o
                INNER JOIN [dbo].[Projects] AS p ON p.[Id] = o.[ProjectId] AND p.[DeletedAt] IS NULL
                WHERE COALESCE(p.[UpdatedAt], p.[CreatedAt]) >= {crawlCutoff}
                  AND (
                      ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Projects'), 'TableFulltextPendingChanges') AS int), 0) > 0
                      OR ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Projects'), 'TableFulltextPopulateStatus') AS int), 0) IN (1, 2, 3, 4)
                  )
                  AND (p.[Name] LIKE {likePattern} ESCAPE N'\' OR p.[Description] LIKE {likePattern} ESCAPE N'\')
                UNION ALL
                SELECT o.[Id], 1 AS [Rank]
                FROM [dbo].[Openings] AS o
                INNER JOIN [dbo].[Teams] AS t ON t.[Id] = o.[TeamId] AND t.[DeletedAt] IS NULL
                WHERE COALESCE(t.[UpdatedAt], t.[CreatedAt]) >= {crawlCutoff}
                  AND (
                      ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Teams'), 'TableFulltextPendingChanges') AS int), 0) > 0
                      OR ISNULL(CAST(OBJECTPROPERTYEX(OBJECT_ID(N'dbo.Teams'), 'TableFulltextPopulateStatus') AS int), 0) IN (1, 2, 3, 4)
                  )
                  AND (t.[Name] LIKE {likePattern} ESCAPE N'\' OR t.[Description] LIKE {likePattern} ESCAPE N'\')
            ) AS h
            GROUP BY h.[Id]
            """);
    }

    private IQueryable<FullTextHit> Empty() =>
        db.Database.SqlQueryRaw<FullTextHit>(
            "SELECT CAST(NULL AS uniqueidentifier) AS [Id], CAST(0 AS int) AS [Rank] WHERE 1 = 0");
}
