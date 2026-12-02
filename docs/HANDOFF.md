# Handoff: Phase 1 refactor in progress

> Last updated 2026-12-02. Read this first in a new session, then `docs/ROADMAP.md` and `docs/adr/0001-clean-architecture.md`.

## Where things stand

- Branch: `refactor/clean-architecture`. Merged to `main` through PR #33 (foundation + Identity), PR #34 (Catalog + Users) and PR #35 (Teams). Keep working on the same branch and open a new PR per module.
- **Phase 0 (hardening the legacy API): done.** Commits `433f6d9` and `aa8e261`.
- **Phase 1 (Clean Architecture): foundation + Identity, Catalog + Users/Profile, Teams, Projects done.** Projects is on the branch in its own PR.
  - New solution under `src/` (Domain, Application, Infrastructure, Api) and `tests/` (Architecture, Application.UnitTests, Api.IntegrationTests), on .NET 10.
  - The legacy `Freeqy-APIs/` project (net9) still builds and stays until every module is ported, then gets deleted. `Freeqy-APIs.sln` contains both the legacy and the new projects, so `dotnet test Freeqy-APIs.sln` runs everything.
  - All tests pass: 5 architecture, 65 unit, 51 integration (Testcontainers SQL Server, needs Docker running), plus 7 legacy.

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

### Projects (what was built)

- Domain: `Project` (aggregate, soft-deletable) with `ProjectMember`, `ProjectInvitation` and `ProjectTechnology`. `OwnerType` is `User` (`OwnerUserId`) or `Team` (`OwnerTeamId`); a check constraint keeps exactly one set.
- Access: `Project.ActorFor(userId, owningTeam)` returns a `ProjectActor` with the effective role. On a team project the team's Owner/Admins count as `Owner` without a membership row. Every rule method takes the actor. Handlers get project, team and actor from `ProjectQueries.LoadProjectAsync`.
- Roles: Owner does everything (only the Owner hands out Lead, changes roles, deletes, moves); Lead edits details, changes status, invites and removes Members, cancels invitations. The owning user can't leave. Private projects return 404 (never 403) to outsiders (`ProjectResults.HideFrom`).
- Create: owned by the caller, or by a team with `teamId` (caller must be team Owner/Admin and joins as Lead). Category is required and technologies are optional (max 20). New references must be active catalog items; ones already on the project are kept if an admin deactivates them.
- Move: `POST {id}/move-to-team` (owning user, Owner/Admin of the target team, team under its 10-project limit). The user stays as Lead. Raises `ProjectMovedToTeam`.
- `ProjectsController` at `/api/v1/projects`: `GET` (visible projects; filters `search`, `status`, `categoryId`, `technologyId`, `teamId`, `ownerUserId`, `mine`), `GET {id}`, `POST`, `PUT {id}`, `PUT {id}/status`, `DELETE {id}`, `POST {id}/move-to-team`, `PUT {id}/members/{userId}/role`, `DELETE {id}/members/{userId}`, `POST {id}/leave`, `GET/POST {id}/invitations`, `DELETE {id}/invitations/{invitationId}`, `GET invitations/mine`, `POST invitations/{id}/accept|decline`.
- `InvitationStatus` moved to `Freeqy.Domain.Common` (shared by team and project invitations).
- Domain events `ProjectInvitationCreated`, `ProjectMemberJoined`, `ProjectMovedToTeam` have no handlers yet (Notifications module).
- Known gap: a public project owned by a private team shows the team's name and id in `owner`.
- Not built: project images/showcase (Phase 3), Openings/Join requests (2.1), Supervisor (2.4), legacy timeline/history endpoints (dropped with `UserProjectHistory`).

### Teams (what was built)

- Domain: `Team` (aggregate, soft-deletable) with `TeamMember` and `TeamInvitation`. All rules live on `Team`: `Invite`, `Accept`, `Decline`, `CancelInvitation`, `ChangeRole`, `TransferOwnership`, `RemoveMember`, `Leave`, `Delete`, plus `CanManage(userId)` and `IsVisibleTo(userId)` for the Projects module to reuse.
- Limits: 50 members per team; a user is in at most 5 teams and owns at most 3 (checked in handlers through `TeamQueries.MembershipCountAsync` / `OwnedCountAsync`, counting live teams only). Invitations expire after 14 days. Team names are unique among live teams.
- Roles: Owner does everything; Admin edits the team, invites Members, removes Members and cancels invitations; only the Owner invites or promotes Admins, transfers ownership (old owner becomes Admin) and deletes. The Owner can't leave.
- Private teams return 404 (never 403) to non-members (`TeamResults.HideFrom`).
- `TeamsController` at `/api/v1/teams`: `GET` (public list, `?mine=true` for mine), `GET {id}`, `POST`, `PUT {id}`, `DELETE {id}`, `PUT {id}/members/{userId}/role`, `DELETE {id}/members/{userId}`, `POST {id}/leave`, `POST {id}/transfer-ownership`, `GET/POST {id}/invitations`, `DELETE {id}/invitations/{invitationId}`, `GET invitations/mine`, `POST invitations/{id}/accept|decline`.
- Domain events `TeamInvitationCreated` and `TeamMemberJoined` are raised but have no handlers yet (Notifications module).
- Deleting a team soft-deletes it and hard-deletes its members and invitations. It is refused (409 `Team.HasProjects`) while the team owns live projects.
- Not built: team avatar/banner (can reuse `IFileStorage`), open join requests (Phase 2.1).

## Decisions for Projects (answered 2026-12-02)

1. A team-owned project keeps its own member list. The team's Owner and Admins manage the project automatically (owner rights); plain team members join the project only by invitation.
2. Deleting a team that still owns live (not deleted) projects is refused with 409. The owner deletes or moves the projects first.
3. Project roles for now: `Owner`, `Lead`, `Member`. Lead edits the project, changes status, invites and removes Members. `Supervisor` comes in Phase 2.4 with Milestones.
4. Status: `Planning`, `Active`, `Completed`, `Archived`. Owner/Lead can move between any of them. Archived projects take no new members or invitations.
5. Invitations by user id only (registered, confirmed, not blocked), expiring after 14 days. Email invitations for unregistered people come later (with Supervisor).
6. Delete is a soft delete by the Owner, with no restore. Archived is the way to pause a project.
7. Ownership moves only User → Team. The user must be the project's owner and Owner/Admin of the target team; they stay in the project as Lead. Team → User and Team → Team wait until needed.
8. Limits: 30 members per project; each owner (User or Team) owns at most 10 live projects.

## Decisions for Teams (answered 2026-12-02)

1. A user can belong to several teams, with limits: member of at most 5 teams, owner of at most 3.
2. A user-owned project can later be moved to a team by its owner, if they are Owner or Admin of that team. The move itself is built in the Projects module; Teams only has to support it.
3. Joining is by invitation only for now: a team Owner/Admin invites a user, who accepts or declines. Openings and join requests come in Phase 2.1.
4. Teams are Public (listed in search, public page) or Private (visible to members only), chosen by the owner.

Team roles (from the roadmap): `Owner`, `Admin`, `Member`.

## Decisions for Users/Profile + Catalog (answered 2026-12-02)

1. Skills: curated list run by admins, plus user suggestions saved as unverified until an admin approves or merges them.
2. Phone number: keep it, private. Shown only in `GET /users/me`, never in the public profile.
3. Cloudinary: keys are available; the owner puts them in user-secrets (`Cloudinary:CloudName/ApiKey/ApiSecret`). Never in the repo or chat.
4. Tracks: a database table with seeded rows; only admins add, edit or deactivate. No Track Requests.

## Remaining Phase 1 module order

1. ~~Identity & Auth~~
2. ~~Catalog (Admin): Tracks, Skills, Technologies, Categories~~
3. ~~Users/Profile: profile, photos (Cloudinary), skills, education, certificates, social links, track, public profile without email/phone, admin block/unblock~~
4. ~~Teams (new): Team, TeamMember, team invitations~~
5. ~~Projects: CRUD, visibility, status, members, invitations; owner is a User or a Team; move to team; team-delete rule~~
6. **Next:** Messaging: DMs, team/project conversations, channels, `LastReadAt`; SignalR hub with a `sub`-based `IUserIdProvider`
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
