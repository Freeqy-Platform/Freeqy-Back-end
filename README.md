# Freeqy-Back-end

ASP.NET Core 9 Web API for the Freeqy platform (users, projects, invitations, real-time chat, meetings, notifications, badges).

## Run with Docker
```
cp .env.example .env     # set MSSQL_SA_PASSWORD
docker compose up --build
```
API: http://localhost:5000 (Swagger in Development). Migrations run on startup when `RUN_MIGRATIONS_ON_STARTUP=true`; startup fails if they fail.

## Run locally
Set `ConnectionStrings:DefaultConnection`, `Jwt:Key` and OAuth secrets with `dotnet user-secrets`, then `dotnet run --project Freeqy-APIs`.

## Tests
`dotnet test Freeqy-APIs.sln`

## Database migrations
Tools are pinned in `dotnet-tools.json` (`dotnet tool restore`).
```
dotnet ef migrations add <Name> --project Freeqy-APIs -o Migrations
dotnet ef database update --project Freeqy-APIs
```
**Existing databases** (created before the migrations were committed) already contain the schema. Mark the baseline as applied instead of re-running it:
```sql
INSERT INTO [__EFMigrationsHistory] (MigrationId, ProductVersion) VALUES (N'20261201233407_InitialCreate', N'9.0.10');
```
(The older history ids in `Freeqy-APIs/seed_migration_history.sql` are obsolete and can be removed from that table.)
