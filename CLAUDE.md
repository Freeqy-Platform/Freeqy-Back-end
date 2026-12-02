# Freeqy-Back-end

ASP.NET Core 10 Web API for the Freeqy platform: students and developers find projects, form teams, chat and meet. Clean Architecture with CQRS (see `docs/adr/0001-clean-architecture.md`). Read `docs/HANDOFF.md` first, then `docs/ROADMAP.md`.

## Commands
- Build: `dotnet build Freeqy.sln`
- Tests: `dotnet test Freeqy.sln` (integration tests use Testcontainers SQL Server, so Docker must be running)
- Run (Docker, with SQL Edge): `cp .env.example .env`, then `docker compose up --build` (API on http://localhost:5000, migrations applied on startup via `Database__MigrateOnStartup=true`)
- Run locally: `dotnet run --project src/Freeqy.Api` with user-secrets `ConnectionStrings:Database`, `Jwt:Key` (32+ chars), `App:FrontendUrl`
- Swagger: enabled in Development. Health: `/health`.
- Secrets (Jwt:Key, ConnectionStrings, Google/GitHub OAuth, Cloudinary, SMTP) are empty in appsettings.json: use user-secrets or env vars. Never commit them.

## Layout
- `src/Freeqy.Domain`: entities, rules, domain events, errors (no dependencies)
- `src/Freeqy.Application`: `Features/<Module>/` commands, queries, validators, handlers (Mediator); event handlers; `IApplicationDbContext`
- `src/Freeqy.Infrastructure`: EF Core (`Persistence/`, single `InitialCreate` migration), Identity/JWT/OAuth, email, Cloudinary, background jobs
- `src/Freeqy.Api`: thin controllers, SignalR hubs (`/hubs/chat`, `/hubs/notifications`), `Dockerfile`
- `tests/`: architecture, application unit, API integration tests
- Modules: Auth, Catalog, Users, Teams, Projects, Messaging, Notifications, Meetings

## Git
- Remote: origin = Freeqy-Platform/Freeqy-Back-end, branch `main`. Push only when the user asks.
- Skills live in `.claude/skills` (copied from the elkhalily project, untracked).
