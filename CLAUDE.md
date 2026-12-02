# Freeqy-Back-end

ASP.NET Core 9 Web API (single project `Freeqy-APIs`) for the Freeqy platform: developers find projects, form teams, chat and get AI analysis.

## Commands
- Build: `dotnet build Freeqy-APIs.sln`
- Run (Docker, with SQL Edge): `docker compose up --build` (API on http://localhost:5000, runs migrations when `RUN_MIGRATIONS_ON_STARTUP=true`)
- Swagger: enabled in Development.
- Secrets (Jwt:Key, ConnectionStrings, Google/GitHub OAuth) are empty in appsettings.json: use user-secrets or env vars. Never commit them.

## Layout (Freeqy-APIs/)
- `Controllers/`: Auth, Users, Projects, ProjectInvitations, ProjectTimeline, Messaging, Meetings, Notifications, Badges
- `Services/`: business logic behind `I*Service` interfaces (registered in `DependencyInjection.cs`)
- `Entities/`, `Persistence/` (EF Core DbContext + `EntitiesConfigurations/`), `Contracts/` (request/response DTOs, validators)
- `Hubs/ChatHub.cs`: SignalR at `/hubs/chat`; `BackgroundJobs/`: badge assignment and notification cleanup
- `Authentication/`: JWT + permission-based policies (`[WithPermission]`)

## Git
- Remote: origin = Freeqy-Platform/Freeqy-Back-end, branch `main` (team uses PRs from `dev`). Push only when the user asks.
- Skills live in `.claude/skills` (copied from the elkhalily project).
