# Handoff: Phase 1 refactor in progress

> Last updated 2026-12-02. Read this first in a new session, then `docs/ROADMAP.md` and `docs/adr/0001-clean-architecture.md`.

## Where things stand

- Branch: `refactor/clean-architecture` (built on `chore/remove-ai-and-hardening`). Not merged to `main`.
- **Phase 0 (hardening the legacy API): done.** Commits `433f6d9` and `aa8e261`.
- **Phase 1 (Clean Architecture): foundation + Identity (`3fe21d3`), Catalog + Users/Profile done.**
  - New solution under `src/` (Domain, Application, Infrastructure, Api) and `tests/` (Architecture, Application.UnitTests, Api.IntegrationTests), on .NET 10.
  - The legacy `Freeqy-APIs/` project (net9) still builds and stays until every module is ported, then gets deleted. `Freeqy-APIs.sln` only contains the legacy projects; build the new ones by project path.
  - All tests pass: 5 architecture, 41 unit, 28 integration (Testcontainers SQL Server, needs Docker running), plus 7 legacy.

### Catalog + Users/Profile (what was built)

- `CatalogController` at `/api/v1/catalog/{tracks|skills|technologies|categories}`: anonymous GET (paginated, search), admin POST/PUT (rename, `isActive`). Items are deactivated, never deleted. Names are unique by `NormalizedName` (trimmed, inner spaces collapsed, upper-cased).
- Skills: `POST catalog/skills/suggestions` (any user; returns the existing skill if the name exists; max 10 pending per user). Pending skills can go on a profile right away but only show on the owner's `/me`, not publicly. Admin: `?skillStatus=Pending` to review, `skills/{id}/approve`, `/reject` (hard delete, removed from profiles), `/merge` (moves profiles to an approved target).
- Tracks are seeded by `DatabaseInitializer` from `Track.Defaults` when the table is empty.
- `UsersController` at `/api/v1/users`: `GET` search (auth, paginated, filters: search, trackId, skillId, university, availability), `GET {id}` and `GET by-username/{name}` (anonymous public profile, no email/phone; blocked/unconfirmed → 404), `GET/PUT me`, `PUT me/username`, `PUT me/password` (revokes all refresh tokens), `PUT me/skills|education|certificates|social-links` (replace whole section), `PUT/DELETE me/photo` and `me/banner`, admin `POST {id}/block|unblock` (admins and self can't be blocked).
- Phone number lives on Identity's `PhoneNumber`, set through `PUT me`, returned only in `GET me` → `account`.
- Images: `IFileStorage` (Application) → `CloudinaryFileStorage` (Infrastructure). JPEG/PNG/WebP up to 5 MB, checked by file signature, resized to max 1600px by Cloudinary. The old file is deleted after the new one is saved (a failed delete is only logged). Without keys, Development gets `UnconfiguredFileStorage` (uploads fail with a clear message); other environments refuse to start. Integration tests swap in `InMemoryFileStorage`.
- Enums are serialized as strings (`JsonStringEnumConverter`).
- Not ported on purpose: change email (needs a confirm-new-email flow), admin delete user (account export/deletion is Phase 3), legacy "smart track" endpoint.

## Decisions already made with the owner (don't re-ask)

- Solo back-end dev, preparing for public launch. No frontend consumes the API yet, so routes and contracts can change freely.
- No production data: keep a single `InitialCreate` migration and regenerate it as modules are added.
- Clean Architecture as a big refactor; CQRS on `Mediator` (martinothamar, source-generated). One file per use case: command/query + validator + handler.
- Team is its own entity, built during Phase 1 (module 4).
- Graduation features: Supervisor role, graduation milestone template, University/Faculty/GraduationYear on the profile (fields already on `User`).
- Storage: Cloudinary behind `IFileStorage`.
- Payments later: Paymob + Stripe Connect behind `IPaymentGateway`.
- Drop and don't port: Track Requests flow, Badges + BadgeAssignmentJob, per-message read receipts (use `LastReadAt` per participant), Tags/UserTags, UserProjectHistory. Keep project Channels.

## Decisions for Users/Profile + Catalog (answered 2026-12-02)

1. Skills: curated list run by admins, plus user suggestions saved as unverified until an admin approves or merges them.
2. Phone number: keep it, private. Shown only in `GET /users/me`, never in the public profile.
3. Cloudinary: keys are available; the owner puts them in user-secrets (`Cloudinary:CloudName/ApiKey/ApiSecret`). Never in the repo or chat.
4. Tracks: a database table with seeded rows; only admins add, edit or deactivate. No Track Requests.

## Remaining Phase 1 module order

1. ~~Identity & Auth~~
2. ~~Catalog (Admin): Tracks, Skills, Technologies, Categories~~
3. ~~Users/Profile: profile, photos (Cloudinary), skills, education, certificates, social links, track, public profile without email/phone, admin block/unblock~~
4. **Next:** Teams (new): Team, TeamMember, team invitations
5. Projects: CRUD, visibility, status, members, invitations; owner is a User or a Team
6. Messaging: DMs, team/project conversations, channels, `LastReadAt`; SignalR hub with a `sub`-based `IUserIdProvider`
7. Notifications: in-app + SignalR + preferences
8. Meetings

When every module is ported: delete `Freeqy-APIs/` and `Freeqy-APIs.Tests/`, move the Dockerfile and compose to `src/Freeqy.Api`, rename the solution, update CLAUDE.md and the CI SDK list.

## Conventions in the new code

- Handlers are `public sealed` (the Mediator generator in the Api project needs access). Validators are `internal sealed`.
- Handlers return `Result`/`Result<T>`. Errors are `Error` with `ErrorType`; `ApiController.Problem` maps them to HTTP. Field errors come as `ValidationError`.
- Data access goes through `IApplicationDbContext` (add a DbSet there for each new entity). No repositories.
- Entities inherit `Entity` (Guid v7 id, domain events). EF treats every `Entity` id as `ValueGeneratedNever`. Without that, a new child added through a navigation is saved as an UPDATE and fails.
- `IAuditable` / `ISoftDeletable` are filled by `AuditingInterceptor`. Domain events are published after SaveChanges.
- JWT claims: `sub` (user id), `preferred_username`, `role`. `MapInboundClaims = false`. Read the caller through `ICurrentUser`.
- Every new module needs integration tests (happy path, 401, 403, 404) in `tests/Freeqy.Api.IntegrationTests`, using `FreeqyApiFactory` (captures emails).
- Regenerate the migration:
  `rm -rf src/Freeqy.Infrastructure/Persistence/Migrations` then
  `ConnectionStrings__Database="Server=localhost;Database=Freeqy;Trusted_Connection=True;TrustServerCertificate=True" dotnet ef migrations add InitialCreate -p src/Freeqy.Infrastructure -s src/Freeqy.Api -o Persistence/Migrations`
- The Bash tool's heredocs break on some content; write files with the Write tool.

## Things the owner should know

- The old SA password that used to be hard-coded in `compose.yaml` is still in git history. Rotate it if it was used anywhere real.
- `.claude/skills` is untracked on purpose (not committed).
- Running the new API locally needs `ConnectionStrings:Database`, `Jwt:Key` (32+ chars) and `App:FrontendUrl` (user-secrets). Without SMTP, emails are logged in Development only.
- Cloudinary keys go in user-secrets of `src/Freeqy.Api`: `Cloudinary:CloudName`, `Cloudinary:ApiKey`, `Cloudinary:ApiSecret`. Uploads go under `Cloudinary:RootFolder` (`freeqy` by default; set `freeqy-dev` locally so dev uploads stay apart).
- Integration tests seed an admin (`admin@freeqy.test`) through `Database:SeedAdmin`; use `TestAccounts.CreateUserAsync` / `CreateAdminClientAsync` in new tests.
