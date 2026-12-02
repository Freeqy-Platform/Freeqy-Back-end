# Freeqy-Back-end

ASP.NET Core 10 Web API for the Freeqy platform: users and profiles, teams, projects, invitations, real-time chat, notifications and meetings. Clean Architecture with CQRS; see `docs/adr/0001-clean-architecture.md` and `docs/ROADMAP.md`.

## Run with Docker
```
cp .env.example .env     # set MSSQL_SA_PASSWORD and JWT_KEY
docker compose up --build
```
API: http://localhost:5000 (Swagger in Development, health at `/health`). Migrations are applied on startup (`Database__MigrateOnStartup=true`).

## Run locally
Set `ConnectionStrings:Database`, `Jwt:Key` (32+ characters) and `App:FrontendUrl` with `dotnet user-secrets` in `src/Freeqy.Api` (plus Cloudinary, SMTP and OAuth keys when needed), then:
```
dotnet run --project src/Freeqy.Api
```

## Tests
```
dotnet test Freeqy.sln
```
Integration tests start a SQL Server container with Testcontainers, so Docker must be running.

## Database migrations
Tools are pinned in `dotnet-tools.json` (`dotnet tool restore`). There is no production data yet, so the schema is a single `InitialCreate` migration that is regenerated when the model changes (see `docs/HANDOFF.md`).
