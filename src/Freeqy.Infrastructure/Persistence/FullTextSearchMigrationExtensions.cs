using Microsoft.EntityFrameworkCore.Migrations;

namespace Freeqy.Infrastructure.Persistence;

/// <summary>
/// Full-Text Search catalog and indexes for discovery. SQL Server forbids creating or dropping Full-Text objects
/// inside a user transaction, so every statement runs with <c>suppressTransaction: true</c>.
/// Call <see cref="AddFullTextSearch"/> at the end of <c>InitialCreate.Up</c> and <see cref="DropFullTextSearch"/>
/// at the start of <c>InitialCreate.Down</c> whenever the migration is regenerated.
/// </summary>
public static class FullTextSearchMigrationExtensions
{
    public const string CatalogName = "FreeqyCatalog";

    public static void AddFullTextSearch(this MigrationBuilder migrationBuilder)
    {
        // LANGUAGE 0 (Neutral) + STOPLIST = OFF so mixed Arabic/English text and short tech terms (Go, C, R) index cleanly.
        migrationBuilder.Sql(
            $"""
            IF NOT EXISTS (SELECT 1 FROM sys.fulltext_catalogs WHERE name = N'{CatalogName}')
                CREATE FULLTEXT CATALOG [{CatalogName}] AS DEFAULT;
            """,
            suppressTransaction: true);

        migrationBuilder.Sql(
            $"""
            IF NOT EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE object_id = OBJECT_ID(N'[dbo].[Projects]'))
                CREATE FULLTEXT INDEX ON [dbo].[Projects]([Name] LANGUAGE 0, [Description] LANGUAGE 0)
                KEY INDEX [PK_Projects] ON [{CatalogName}]
                WITH (CHANGE_TRACKING = AUTO, STOPLIST = OFF);
            """,
            suppressTransaction: true);

        migrationBuilder.Sql(
            $"""
            IF NOT EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE object_id = OBJECT_ID(N'[dbo].[Teams]'))
                CREATE FULLTEXT INDEX ON [dbo].[Teams]([Name] LANGUAGE 0, [Description] LANGUAGE 0)
                KEY INDEX [PK_Teams] ON [{CatalogName}]
                WITH (CHANGE_TRACKING = AUTO, STOPLIST = OFF);
            """,
            suppressTransaction: true);

        migrationBuilder.Sql(
            $"""
            IF NOT EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE object_id = OBJECT_ID(N'[dbo].[Openings]'))
                CREATE FULLTEXT INDEX ON [dbo].[Openings]([Title] LANGUAGE 0, [Description] LANGUAGE 0)
                KEY INDEX [PK_Openings] ON [{CatalogName}]
                WITH (CHANGE_TRACKING = AUTO, STOPLIST = OFF);
            """,
            suppressTransaction: true);
    }

    public static void DropFullTextSearch(this MigrationBuilder migrationBuilder)
    {
        foreach (var table in new[] { "Openings", "Teams", "Projects" })
        {
            migrationBuilder.Sql(
                $"""
                IF EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE object_id = OBJECT_ID(N'[dbo].[{table}]'))
                    DROP FULLTEXT INDEX ON [dbo].[{table}];
                """,
                suppressTransaction: true);
        }

        migrationBuilder.Sql(
            $"""
            IF EXISTS (SELECT 1 FROM sys.fulltext_catalogs WHERE name = N'{CatalogName}')
                DROP FULLTEXT CATALOG [{CatalogName}];
            """,
            suppressTransaction: true);
    }
}
