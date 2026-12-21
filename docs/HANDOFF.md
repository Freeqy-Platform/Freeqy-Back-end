# Handoff: Phase 3 done (deploy pipeline ready, not deployed yet), Phase 4 after deploy and feedback

> Last updated 2026-12-21 (Phase 3.5 Deploy). Read this first in a new session, then `docs/ROADMAP.md` and `docs/adr/0001-clean-architecture.md`.

## Where things stand

- Branch: `refactor/clean-architecture`. Merged to `main` through PR #33 (foundation + Identity), PR #34 (Catalog + Users), PR #35 (Teams), PR #36 (Projects), PR #37 (Messaging), PR #38 (Notifications), PR #39 (Meetings), PR #40 (Phase 1 cleanup), PR #41 (Phase 2.1 Openings and Join Requests), PR #42 (Phase 2.2 Discovery and Matching), PR #43 (Phase 2.3 Tasks and Kanban), PR #44 (Phase 2.4 Milestones), PR #45 (Phase 2.5 Resources and Files), PR #46 (Phase 2.6 Activity Log) PR #47 (Phase 3.1 Public Portfolio) PR #48 (Phase 3.2 Endorsements and Showcase) and PR #49 (Phase 3.3 Moderation and Trust) and PR #50 (Phase 3.4 Production readiness). Phase 3.5 is on `feat/phase-3.5-deploy` with its own PR. Open a new branch and PR per sub-phase.
- **Phase 0 (hardening the legacy API): done.** Commits `433f6d9` and `aa8e261`.
- **Phase 1 (Clean Architecture): done.** Every module is ported and merged (Meetings, the last one, in PR #39). The cleanup removed the legacy project.
  - New solution under `src/` (Domain, Application, Infrastructure, Api) and `tests/` (Architecture, Application.UnitTests, Api.IntegrationTests), on .NET 10.
  - The legacy `Freeqy-APIs/` and `Freeqy-APIs.Tests/` projects (net9) are deleted. The solution is now `Freeqy.sln` (only `src/` and `tests/`). The Dockerfile is `src/Freeqy.Api/Dockerfile` (build context: repo root); `compose.yaml` stays at the root so it keeps reading `.env`, and now runs the new API. CI uses only the .NET 10 SDK and also builds the Docker image.
- **Phase 2.1 (Openings and Join Requests): done** (merged in PR #41).
- **Phase 2.2 (Discovery and Matching): done** (merged in PR #42).
- **Phase 2.3 (Tasks and Kanban): done** (merged in PR #43).
- **Phase 2.4 (Milestones, graduation projects, Supervisor): done** (merged in PR #44).
- **Phase 2.5 (Resources and Files): done** (merged in PR #45).
- **Phase 2.6 (Activity Log): done** (merged in PR #46). **Phase 2 is done.**
- **Phase 3.1 (Public Portfolio): done** (merged in PR #47).
- **Phase 3.2 (Endorsements and Project Showcase): done** (merged in PR #48).
- **Phase 3.3 (Moderation and Trust): done** (merged in PR #49).
- **Phase 3.4 (Production readiness): done** (merged in PR #50).
- **Phase 3.5 (Deploy): built**, see below. **Phase 3 is done** on the code side. Nothing is deployed yet: the owner provides the VPS, domain, DNS, GitHub environments and secrets (checklist in `docs/deployment.md`), then the first merge to `main` deploys staging.
- All tests pass: 5 architecture, 339 unit, 301 integration (Testcontainers SQL Server 2022 + Full-Text Search, needs Docker running).

### Deploy (what was built, Phase 3.5)

- Pipeline (`.github/workflows/deploy.yml` + reusable `deploy-env.yml`): after CI succeeds on a push to `main`, `prepare` (sha, tag = full commit sha, content tag of the DB image `fts-<12 hex>` from `docker/mssql-fts/`), `publish` (API image `ghcr.io/<owner>/freeqy-api:<sha>` and `:main`; the DB image only when its content tag is missing), `deploy-staging` (environment `staging`), then `deploy-production` (environment `production`, gated by the owner's required reviewer). `workflow_dispatch` (main only) redeploys a given sha to one environment without publishing. Least-privilege permissions, per-environment concurrency without cancelling, only official actions, plain `ssh`/`scp` with a pinned `known_hosts`. Every secret is validated (names only in errors; one-line values without spaces, quotes or `$`; SA password without `;`; `FRONTEND_URL` an https origin without a path) and written under `umask 077` to `app.env`/`db.env` (mode 600 on the server) and `deploy.env`; the GHCR token goes over ssh stdin into a throwaway docker config. CI got `permissions: contents: read` and concurrency.
- Server (`deploy/`): one VPS, `/opt/freeqy/{edge,staging,production}`. `edge/` is a shared Caddy 2 (automatic Let's Encrypt, HTTP/3, zstd/gzip, 60 MB body limit, no access log because SignalR sends the token in the query string, `X-Robots-Tag: noindex` on staging) owning the `freeqy-edge` network (172.30.0.0/24, Caddy fixed at 172.30.0.2). `app/compose.yaml` per environment: `api` (read-only, `/tmp` tmpfs, `cap_drop: ALL`, no-new-privileges, 768m, `127.0.0.1:5000` production / `5001` staging for the health check, alias `freeqy-<env>-api`, `ASPNETCORE_ENVIRONMENT=Production` for both, trusts only `KnownProxies=172.30.0.2`), `db` (SQL Server FTS image, Express by default (`MSSQL_PID`), memory capped), `backup` (nightly, 7 days); db and backup on an internal network with no host ports. Log rotation everywhere.
- `deploy/scripts/deploy.sh <env> <tag>`: lock per stack, registry login in a temporary docker config, pull, backup first (skipped while the database doesn't exist yet; a failed backup stops the deploy), `up -d`, wait for `/health/ready` (180 s), on failure print the logs and roll back to the previous healthy tag (exit 1), record `.current-tag`/`.previous-tag`, prune old images not recorded by any stack. Rollback doesn't undo a migration: restore the backup (`docs/operations.md`). `edge-up.sh` validates and reloads Caddy. `setup-server.sh` (owner only, root, once): Docker from the official repo, key-only `deploy` user, ufw allowing the detected sshd port(s) and 80/443, folders.
- Tested locally only: shellcheck, `compose config`, `caddy validate`, and full runs of `deploy.sh` against local images (first deploy, redeploy with backup, new tag, broken tag rolled back, broken first deploy not recorded) and through Caddy (forwarded headers trusted, WebSockets, body limit). The workflows have never run on GitHub.
- API: Data Protection keys are stored in the database (`DataProtectionKeys` table, application name `freeqy`), so email confirmation and reset links survive restarts and deploys (they were ephemeral). The keys aren't encrypted: protect database backups like secrets. Migration `InitialCreate` regenerated (only that table changed).
- Docs: `docs/deployment.md` (architecture, one-time server setup, DNS A records only, GitHub environments, every secret and variable and how to generate it, GHCR access, first deploy, approving production, redeploy/rollback, restore, owner checklist); `docs/operations.md` points to it.
- Secret names: GitHub forbids the `GITHUB_` prefix, so the GitHub OAuth app secrets are `GH_OAUTH_CLIENT_ID` / `GH_OAUTH_CLIENT_SECRET`. Optional: `SSH_PORT`, `SEED_ADMIN_EMAIL`/`SEED_ADMIN_PASSWORD` (first admin, needed to publish the legal documents), Seq and OTLP; variables `API_DOMAIN`, `STAGING_API_DOMAIN`, `ACME_EMAIL` and tuning (`MSSQL_PID`, `MSSQL_MEMORY_LIMIT_MB`, `DB_MEM_LIMIT`, `BACKUP_*`).
- Known gaps: the `workflow_run` trigger works only once `deploy.yml` is on `main`; GitHub-hosted runners need SSH reachable from varying IPs; backups stay on the server (copy them off it, see `docs/operations.md`); the DB connects as `sa` (a dedicated login would be tighter); IPv6 clients need Docker IPv6 to keep their real IP (hence A records only); staging and production share one VPS (8 GB RAM minimum).

### Production readiness (what was built, Phase 3.4)

- Platform (`src/Freeqy.Api/Infrastructure/PlatformSetup.cs` and middleware): security headers on every response, errors included (`nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`, `Permissions-Policy` turning off camera/mic/geolocation/payment/usb..., CSP `default-src 'none'; frame-ancestors 'none'`, Swagger exempt in Development only); no `Server` header. HSTS (1 year, includeSubDomains, before the exception handler) and HTTPS redirection in Production only (health probes are never redirected). ForwardedHeaders (XFor, XProto) first in the pipeline, from `ForwardedHeaders:KnownProxies` / `KnownNetworks` / `TrustAll` (false), so rate limits and logs see the real IP. `X-Correlation-Id` (kept when 1-64 safe chars, else the trace id) in the response, the log context and the trace.
- Monitoring: Serilog (console, and Seq when `Seq:ServerUrl` is set, `Seq:ApiKey` optional) with request logging (health probes at Verbose); OpenTelemetry traces (ASP.NET Core, HttpClient, SqlClient) and metrics (ASP.NET Core, HttpClient, runtime), service `freeqy-api`, OTLP exporter only when `OpenTelemetry:OtlpEndpoint` or `OTEL_EXPORTER_OTLP_ENDPOINT` is set. `/health` is liveness (no checks), `/health/ready` checks the database; both anonymous and not rate-limited.
- Startup validation (`ProductionSecretsValidator`, Production only): refuses to start, listing every problem, when `Jwt:Key` (32+, not the `change-me` placeholder), `ConnectionStrings:Database`, `App:FrontendUrl` (absolute, not localhost), `Cors:AllowedOrigins` (not localhost), Cloudinary or SMTP are missing; Google/GitHub sign-in are all-or-nothing (unset is a warning).
- Packages: Identity/ASP.NET 10.0.16 and a transitive pin of `Microsoft.Bcl.Cryptography` 10.0.16 (`CentralPackageTransitivePinningEnabled`) fix the NU1902/NU1903 advisories; the build has 0 warnings.
- Emails (`Infrastructure/Email/EmailLayout.cs`, `EmailTemplates.cs`): one layout (text logo, heading, content, button with a copy-the-link fallback, account-email footer), every email sent as HTML plus plain text (multipart through MimeKit; `IEmailSender` gained a text overload with a default), every value HTML-encoded, English only. New: welcome (after the first confirm), password changed (reset and change), account blocked (admin block and report resolution with BlockUser, only when newly blocked), deletion code, deletion requested/cancelled/completed. Every send is try/catch + log, registration included: an email failure never fails a request. The old `Email/Templates/*.html` files are gone. Settings link `{App:FrontendUrl}/settings`, reset link `{App:FrontendUrl}/forgotPassword` (adjust to the frontend routes).
- Legal (`Freeqy.Domain.Legal`, `Features/Legal`): `LegalDocument` (Terms/Privacy, versions counting up per type, content and/or url, change summary, unique `(Type, Version)`) and `LegalAcceptance` (user, document, type, version, IP, time; unique per user and document). Anonymous `GET /api/v1/legal/terms`, `/privacy` (current version, 404 when none) and `/{type}/versions`; `POST /api/v1/legal/accept` (`documentIds` or `types`, idempotent, 409 `Legal.NotCurrent` for an old version); admin `POST /api/v1/admin/legal` (version defaults to current + 1; not greater 409 `Legal.VersionNotGreater`). Register requires `acceptTerms: true` (400 `User.TermsNotAccepted`) and records acceptance of the current versions with the IP; OAuth sign-ups accept later. `GET users/me` has `mustAcceptTerms` and `deletionScheduledFor` (private response only). The API isn't locked.
- Account deletion (`Features/Account`, `AccountController` at `/api/v1/users/me`): `GET deletion` (pending, dates, `hasPassword`), `POST deletion/code` (6-digit code by email for accounts without a password, Identity's email token, nothing stored; 409 `Account.HasPassword`), `POST deletion` (`password` or `code`; wrong ones count toward the sign-in lockout and the endpoint uses the `authentication` rate limit; 409 `User.OwnsProjectsOrTeams`; schedules in 14 days, revokes refresh tokens, emails), `DELETE deletion` (cancel, 409 when nothing pending). While pending the user can sign in but can't create a team or personal project or be handed a team (409 `User.DeletionPending`).
- `AccountDeletionJob` (hourly, `Account:DeletionJobEnabled/IntervalMinutes/BatchSize`) runs `ProcessDueAccountDeletionsCommand`: each due user in its own scope; failures are skipped for the rest of the run. An owner at that point has the deletion cancelled and is emailed. Otherwise memberships and supervisor roles end through the domain, `User.Anonymize` wipes the row ("Deleted user", `deleted-{id:N}`, no email/phone/password, locked out, sections/images/sessions/block reason cleared), and in one transaction (with the row's concurrency stamp, so a cancel in between wins) it deletes notifications they received or caused, preferences, blocks both ways, endorsements by or about them, pending join requests, invitations (team, project, supervisor) to or from them, portfolio settings, Identity roles/logins/claims/tokens, and clears the IP on their terms acceptances. Kept as "Deleted user": messages, activity, tasks, comments, files, meetings, reports. Then photo/banner files are deleted and the "deleted" email goes to the old address. Deleted users: access tokens rejected at once (`OnTokenValidated`, cached `Authentication:DeletedAccountCacheSeconds` 60, 0 in tests), no sign-in, profile 404, no new notifications, DMs with them read-only, no new endorsements about them.
- Export: `GET /api/v1/users/me/export` downloads `freeqy-export-yyyy-MM-dd.json` (profile, account, memberships, tasks, endorsements, their own messages (10,000), activity, reports filed, blocks, acceptances, notifications (message previews dropped), files as 24-hour signed links); other users only as id and username; once an hour per user (409 `User.ExportTooSoon`, in memory per instance).
- Ops: `compose.yaml` adds optional `seq` (profile `observability`, UI on 127.0.0.1:5341) and `backup` (profile `backup`, daily at `BACKUP_TIME` UTC, keeps `BACKUP_RETENTION_DAYS` 7) services and a `sql-backups` volume; plain `docker compose up` behaves as before. `scripts/backup-db.sh|ps1` (BACKUP WITH CHECKSUM + VERIFYONLY, retention) and `restore-db.sh|ps1` (confirmation unless `--yes`, restore under another name for drills); passwords only through `SQLCMDPASSWORD`. `.env.example` documents every variable with placeholders. `docs/operations.md`: secrets, proxy and HTTPS, health, logs and traces, rate limits, backups and restore drill, deletion job, legal documents, incident checklists.
- No schema change after the shared pieces: the migration `InitialCreate` (regenerated once for the deletion columns and the legal tables) is unchanged by the slices.
- Known gaps: the export throttle and rate limiters are in memory (one instance); a suspended project/team owner can't delete their account until it is unsuspended; `ProblemDetails.traceId` is the request id, not the correlation id; no API healthcheck inside compose (the runtime image has no curl; probe `/health/ready` from the proxy); the deletion-requested email links to a guessed frontend route; no support address in the emails.

### Moderation and Trust (what was built, Phase 3.3)

- Domain (`Freeqy.Domain.Moderation`): `Report` (table `Reports`; `TargetType` User/Project/Team/Message/Endorsement/Showcase, `TargetId` (the project id for a showcase), `TargetOwnerId` (the user, owning user or team Owner, sender, writer), `Reason`, `Details` 1000, `Snapshot` 2000 (the target's text when reported), `Status` Open/InReview/Resolved/Dismissed, reviewer, `Action` None/RemoveContent/BlockUser, `AdminNote` 1000, closed by/at; filtered unique index: one open report per reporter and target). Events `ReportClosed` (to the reporter) and `ReportedContentRemoved` (to the owner, raised only by the report the admin acted on, and only when something was really removed). `UserBlock` (table `UserBlocks`, unique `(BlockerId, BlockedId)`, check not self, up to 500 per user, event `UserBlocked`).
- Suspension: `Project.SuspendedAt` / `Team.SuspendedAt` with `IsSuspended`, `IsPublic` (Public and not suspended), `Suspend`, `Unsuspend`. A suspended project or team is hidden from outsiders like a private one (404, out of every list, search, discovery, openings browse, portfolio, showcase, public endorsements) and read-only for members: edit, status, delete, move to team, invitations (members and supervisors), accepting, join requests, board/milestones/resources (`BoardScope.IsReadOnly`), opening create/edit/reopen, meeting schedule/edit, showcase edits, endorsement writing all give 409 `Project.Suspended` / `Team.Suspended` (or `Task.BoardReadOnly`). Role changes, removing members, leaving, closing openings and cancelling meetings still work. A suspended team gets no new projects. Details responses have `isSuspended`.
- `ProjectShowcase.RemovedByAdminAt`: an admin takedown unpublishes it and publishing gives 409 `Showcase.RemovedByAdmin` until an admin restores it.
- `ReportsController` (`[Authorize]`): `POST /api/v1/reports` (`targetType`, `targetId`, `reason`, `details?`; 201; the reporter must see the target, else 404 `Report.TargetNotFound`; self 400; Other without details 400; open duplicate 409 `Report.AlreadyReported`; rate limit `reports`), `GET /api/v1/reports/mine` (no admin note, action, reviewer, owner or snapshot). Nobody is notified on create. Reporting someone you blocked is allowed.
- `BlocksController` at `/api/v1/users/me/blocks`: `GET` (users the caller blocked; no email/phone), `PUT {userId}` (204, idempotent; self 400; unknown/unconfirmed/account-blocked 404; 409 `UserBlock.TooMany`), `DELETE {userId}` (204, idempotent). Commands are `BlockMemberCommand`/`UnblockMemberCommand` (the admin account block keeps `BlockUserCommand`).
- `UserBlockedHandler` (no notifications): cancels pending team/project invitations between the two, quietly rejects pending join requests in both directions on openings the other manages (`Opening.RejectQuietly`, no event), deletes pending endorsements between them. Accepted endorsements stay but are left out of public views while blocked.
- Block enforcement (mutual, never says who blocked whom): DM start 404 `Conversation.UserNotFound`; posting/editing in the DM 403 `Conversation.ReadOnly` (`canWrite` false; deleting your own message still works; typing refused); team/project/supervisor invitations and accepting them 403 `UserBlock.Blocked`; endorsements: writing, editing and accepting 403 (declining works); join requests: applying when blocked with any manager of the host and accepting 403; user search, suggested members leave them out; public profile and portfolio 404 for the signed-in pair (anonymous unaffected). Shared projects and group chats are untouched.
- `AdminController` at `/api/v1/admin` (`[Authorize(Roles = Admin)]`): `GET stats` (users total/confirmed/blocked/new 7 and 30 days, projects by status and suspended, teams, open openings, open reports, pending skills, sign-ups per day for 30 days), `GET users?search=&blocked=&confirmed=&role=` and `GET users/{id}` (email, phone and counts; admin only), `GET reports?status=&targetType=&reason=` (grouped by target, default open, ordered by count), `GET reports/{id}` (report, other reports on the target, the target's current state), `POST reports/{id}/review`, `POST reports/{id}/resolve` (`action`, `note?`; RemoveContent: message removed (files deleted), endorsement deleted, showcase taken down, project/team suspended; BlockUser: the owner's account blocked and sessions revoked, admins refused; every open report on the target is closed), `POST reports/{id}/dismiss` (`note?`, closes all open reports on the target), `POST projects/{id}/unsuspend`, `POST teams/{id}/unsuspend`, `POST projects/{id}/showcase/restore`. `IApplicationDbContext` now exposes Identity's `Roles` and `UserRoles`.
- Notifications: `ReportResolved` (to the reporter, can be turned off; never the note or the admin) and `ContentRemoved` (to the owner, can't be turned off; never the reporter). `Notification.ReportId`.
- Rate limits (per user, per IP when anonymous; config `RateLimiting:<Name>`): `reports` 10/h, `messages` 30/min (send, edit), `direct-conversations` 20/h, `uploads` 30/h (message files, photo, banner, resource files, task attachments, showcase images), `invitations` 30/h (team, project, supervisor invitations, join requests, endorsement write/edit), `public-search` 60/min per IP for anonymous GETs (projects, teams, openings, profiles, portfolio, showcase, catalog). 429 has `Retry-After` and ProblemDetails. Integration tests raise every limit; `RateLimitTests` use their own low-limit hosts.
- Migration `InitialCreate` regenerated (tables `Reports`, `UserBlocks`; columns `Projects.SuspendedAt`, `Teams.SuspendedAt`, `ProjectShowcases.RemovedByAdminAt`, `Notifications.ReportId`).
- Known gaps: two admins closing the same report at once both succeed (no concurrency token, so the reporter can get two notifications); a public project owned by a private or suspended team still shows the team's name in `owner` (older gap); chat in a suspended project's channels still works; supervisor invitations aren't cancelled when a block is made (accepting them is refused); join-request cleanup and the apply check run in both directions (stricter than decision 5, consistent with a mutual block); no reports UI flow for appeals; rate limiters are in memory (one instance; scale-out needs a distributed limiter).

### Endorsements and Project Showcase (what was built, Phase 3.2)

- Endorsements, domain (`Freeqy.Domain.Endorsements`): `Endorsement` (table `Endorsements`, unique `(ProjectId, AuthorId, EndorsedUserId)`, hard delete) with `EndorsementSkill` children (up to 3, composite key, FK to `Skills` with no cascade; skill merge moves them). `Status` `Pending`/`Accepted`/`Declined`, `IsHidden`, `AuthorRole` (`Owner`/`Lead`/`Supervisor`, what the writer was when they wrote or last edited it), text 20-1000. `EndorsementRules.CanWrite`: the writer is a manager (Owner/Lead, with the owning team's Owner/Admins) or a supervisor, not the endorsed user; the project is Active or Completed; the endorsed user is a current member or has a `MemberLeft`/`MemberRemoved` entry. `Edit` (writer only) goes back to `Pending` and unhides; `Accept`/`Decline` (endorsed user, Pending only, 409 `Endorsement.NotPending`); `SetHidden` (endorsed user, Accepted only, 409 `Endorsement.NotAccepted`). Events `EndorsementSubmitted` (`IsEdit`) and `EndorsementAccepted`.
- `EndorsementsController` at `/api/v1` (`[Authorize]`):
  - `POST projects/{projectId}/endorsements` (`endorsedUserId`, `text`, `skillIds?`) → 201. Members 403 `Endorsement.NotAllowed`, public outsiders 403, private outsiders 404 `Project.NotFound`; self 400; not a member 404 `Endorsement.MemberNotFound`; Planning/Archived 409 `Endorsement.ProjectNotEligible`; duplicate 409 `Endorsement.AlreadyExists`; skills must be approved and active (400 `Endorsement.SkillNotFound`; kept ones survive deactivation on edit).
  - `GET endorsements/received|written?status=&page=&pageSize=` (newest first, deleted projects left out), `GET endorsements/{id}`, `PUT endorsements/{id}` (`text`, `skillIds?`), `DELETE endorsements/{id}`, `POST endorsements/{id}/accept|decline`, `PUT|DELETE endorsements/{id}/hidden`. Only the writer and the endorsed user see an endorsement (404 for anyone else); the other party trying the wrong action gets 403 (`Endorsement.NotAuthor` / `Endorsement.NotEndorsedUser`).
- Public view (`EndorsementQueries.PubliclyShown`): accepted, not hidden, on a live Public Active/Completed project the endorsed user didn't hide from their portfolio, by a writer who isn't blocked. The portfolio gets `endorsements` (all of them) and `endorsements` on each member project, plus `totals.endorsements`; the owner's view also lists hidden ones (`isHidden`, also set when the project is hidden). `PublicProfileResponse.endorsementCount` counts the public ones (0 when the portfolio is private).
- Notifications (both can be turned off): `EndorsementReceived` (to the endorsed user, on create and on edit) and `EndorsementAccepted` (to the writer). `Notification` has a new `EndorsementId`.
- Showcase, domain (`Freeqy.Domain.Showcases`): `ProjectShowcase` (table `ProjectShowcases`, unique `ProjectId`, `IAuditable`) with `Summary` (300), `Body` (markdown, 10,000), `DemoUrl`, `RepoUrl`, `IsPublished`, `PublishedAt`; `ShowcaseLink` children (up to 5, label 50, http/https url 1024) and `ShowcaseImage` children (up to 8, `StorageKey`, public `Url`, `Caption` 200, contiguous `Position`, exactly one `IsCover` while there are any: the first image, and a deleted cover passes to the first remaining one). Publishing needs a summary; clearing it unpublishes. `ShowcaseRules.IsLive` = published and the project is Public and Completed.
- `ShowcaseController` at `/api/v1/projects/{projectId}/showcase`:
  - `GET` (anonymous): 404 `Showcase.NotFound` unless live. Project basics, category, public team only, technologies, text and links, ordered images with `coverImageUrl`, `members` (current and former, role (last role for former ones), contribution from the log, like the portfolio) and current `supervisors`. Members and supervisors with a private portfolio, a blocked or unconfirmed account, or who hid the project from their portfolio are left out. No email or phone.
  - `GET draft`: members (with the owning team's Owner/Admins) and supervisors, live or not (`isPublished`, `isLive`, `canEdit`); public outsiders 403 `Showcase.NotAMember`, private 404; 404 `Showcase.NotFound` before the first edit.
  - Managers only (others 403 `Showcase.NotAllowed`, private outsiders 404): `PUT` (`summary`, `body`, `demoUrl`, `repoUrl`, `links`; creates the showcase; blanks cleared, links replaced), `POST publish|unpublish`, `POST images` (multipart `file`, `caption?`; JPEG/PNG/WebP up to 5 MB checked by signature, public Cloudinary upload under `projects/{id}/showcase`, resized like profile images; creates the showcase; 409 `Showcase.TooManyImages` before uploading), `PUT images/order` (`imageIds`, every image once), `PUT images/{imageId}` (`caption`), `PUT images/{imageId}/cover`, `DELETE images/{imageId}` (saved first, then deleted from storage).
  - Any project status can be edited; drafts stay hidden until the project is Public and Completed.
- `ShowcaseCleanupHandler`: `ProjectDeleted` deletes the showcase and its images from storage (failures logged).
- Portfolio projects (member and supervised) have `hasShowcase` and `showcaseCoverUrl` when the showcase is live.
- Migration `InitialCreate` regenerated (new tables `Endorsements`, `EndorsementSkills`, `ProjectShowcases`, `ShowcaseImages`, `ShowcaseLinks`; column `Notifications.EndorsementId`).
- Known gaps: no endorsement on the public profile itself beyond the count (the list is on the portfolio); endorsements of an endorsed user who is later blocked aren't touched (their portfolio is 404 anyway); a race between two identical endorsements hits the unique index (500) instead of 409; the Cloudinary public image upload is covered only by the fake storage in tests (same call as profile photos); no showcase page by slug; no realtime events.

### Public Portfolio (what was built, Phase 3.1)

- Domain (`Freeqy.Domain.Portfolios`): `PortfolioHiddenProject` (table `PortfolioHiddenProjects`, unique `(UserId, ProjectId)`, cascades with the user), `User.IsPortfolioPrivate` + `SetPortfolioPrivate`, `PortfolioErrors` (`Portfolio.NotFound`, `Portfolio.ProjectNotFound`) and `PortfolioRules`: `IsShown` (Public and Active/Completed), `LastRole` (a former member's last role from the log) and `MilestoneCreditFor` (distinct milestones submitted, and approvals credited to the latest submitter before them).
- `ProjectMemberJoined` now carries `Role` (the invitation's role, Member for join requests), and the `MemberJoined` entry stores it in `Detail`.
- Application (`Features/Portfolios/Portfolio.cs`): `PortfolioReader` finds the candidate projects (current memberships, former ones from `MemberLeft`/`MemberRemoved` entries, current supervisions, former ones from `SupervisorLeft`/`SupervisorRemoved`), keeps only live Public Active/Completed projects, and counts contribution from `ActivityEntries` only: distinct tasks completed, tasks created, milestone credit, total entries by the user (a merged move counts once). Supervised projects get `milestonesReviewed` (approvals and change requests by them).
- `PortfolioController`:
  - `GET /api/v1/portfolio/{userName}` (anonymous): 404 `Portfolio.NotFound` for missing, unconfirmed, blocked or private accounts. Hidden projects left out.
  - `GET /api/v1/users/me/portfolio`: the owner's view, hidden projects flagged (`isHidden`), `isPrivate` set; works while private.
  - `PUT /api/v1/users/me/portfolio/visibility` `{ isPrivate }`.
  - `PUT|DELETE /api/v1/users/me/portfolio/hidden-projects/{projectId}`: hide or show; both idempotent; a project that isn't on the portfolio (not a member, private, wrong status, deleted, unknown) gives 404 `Portfolio.ProjectNotFound`.
- Response: profile basics (no email or phone), `totals` (projects, completed, tasks completed/created, milestones submitted/approved, supervised; hidden projects never count), `projects` (Completed first, then newest; role, `isCurrentMember`, category, dates, technologies, `team` only for a public owning team, `contribution`), `supervised`, `technologies` (distinct across the counted member projects, with `projectCount`).
- Migration `InitialCreate` regenerated (new table `PortfolioHiddenProjects`, column `Users.IsPortfolioPrivate`).
- Known gaps: team Owner/Admins who manage a team project without a membership row don't get it on their portfolio; `MemberJoined` entries written before this change have no role (read as Member); no endorsements or showcase yet (3.2).

### Activity Log (what was built, Phase 2.6)

- Domain (`Freeqy.Domain.Activities`): `ActivityEntry` (table `ActivityEntries`, never deleted) with `ProjectId`, `Type` (`ActivityType`, stored as text), `Category` (`Project`/`Members`/`Tasks`/`Milestones`/`Resources`/`Meetings`, from `ActivityTypes.CategoryOf`), `ActorId`, `TargetUserId?` (removals, role changes), `TaskId?`/`MilestoneId?`/`ResourceId?`/`MeetingId?` (not foreign keys, so entries outlive the items), `Title` (the item's name at the time, 200), `Detail` (status, role or resource kind, 50), `Count`, `CreatedAt`, `OccurredAt`. Factories per category (`ForProject`, `ForMember`, `ForTask`, `ForTaskMove`, `ForMilestone`, `ForResource`, `ForMeeting`); a type of another category throws.
- Merging: `TryMergeMove` folds a move of the same task by the same person into the task's latest entry when it is a `TaskMoved` less than 10 minutes old (`MergeWindow`): latest column in `Detail`, `Count` + 1, `OccurredAt` moved. A move to Done is always its own `TaskCompleted`. Reorders inside a column aren't logged.
- New domain events (the log is built only from events): `TaskCreated`, `TaskMoved.FromStatus`, `MilestoneCreated`, `MilestoneStarted`, `MilestoneReopened`, `ProjectUpdated`, `ProjectStatusChanged` (only when the status really changes), `ProjectCreated.CreatedById`, `ProjectResourceAdded`, `ProjectResourceDeleted` (raised by `ProjectResource.Delete`, published after the hard delete).
- `ActivityRecorder` (Application, `Features/Activities`) handles: `ProjectCreated`, `ProjectUpdated`, `ProjectStatusChanged`, `ProjectMovedToTeam` (team name as title), `ProjectMemberJoined`, `ProjectMemberLeft` (`MemberLeft` or `MemberRemoved`), `ProjectMemberRoleChanged`, `SupervisorJoined`, `SupervisorRemoved` (`SupervisorLeft` or `SupervisorRemoved`), `TaskCreated`, `TaskMoved`, `TaskDeleted` (title read from the soft-deleted row), `MilestoneCreated/Started/Submitted/Reviewed/Reopened` (approved or changes requested), `ProjectResourceAdded/Deleted`, `MeetingScheduled/Cancelled` (project meetings only). Failures are logged; an unsaved entry is detached from the shared DbContext. The Graduation template milestones aren't logged.
- Realtime: `IBoardNotifier.ActivityAddedAsync` → `ActivityAdded(entry)` on `/hubs/board` to the project's group (members and supervisors). A merged move is pushed again with the same id (clients replace it).
- `ActivityController` at `/api/v1` (`[Authorize]`):
  - `GET projects/{projectId}/activity?category=&actorId=&page=&pageSize=`: members (with the owning team's Owner/Admins) and supervisors; public outsiders 403 `Task.NotAllowed`, private outsiders and deleted projects 404.
  - `GET activity/mine?projectId=&category=&page=&pageSize=`: the projects the caller is a member or supervisor of, or manages through the owning team. Another project's id gives an empty page.
  - Newest first (`OccurredAt`), `PagedResponse<ActivityEntryResponse>` with `projectName`, `actor`/`targetUser` (id, username, names, photo; never email or phone), the item ids, `title`, `detail`, `count`, `occurredAt` (UTC).
- Soft-deleted projects keep their entries; both routes hide them. People who leave lose access like the board.
- Migration `InitialCreate` regenerated (new table `ActivityEntries`, indexes `(ProjectId, OccurredAt)`, `(ProjectId, Category, OccurredAt)`, `TaskId` filtered, `ActorId`).
- Known gaps: no team log; no entries for task edits, labels, comments, checklist, milestone edits/deletes, meeting edits or invitations; not on public profiles yet (Phase 3 portfolio reads this table for contributions); entries store codes (type, detail), not sentences, so clients write the text.

### Resources and Files (what was built, Phase 2.5)

- Storage: `IFileStorage` gained `UploadPrivateFileAsync` (Cloudinary raw upload, type `authenticated`, public id `{RootFolder}/{folder}/{guid}{ext}`; key `raw:{publicId}`) and `GetDownloadUrl` (Cloudinary `DownloadPrivate`, signed, `attachment` with the original file name, computed locally). `DeleteAsync` deletes both kinds (profile image keys have no prefix). `UnconfiguredFileStorage` refuses private uploads in Development without keys. Integration tests use `InMemoryFileStorage` (fake links `https://files.test/download/{key}?...`, `KeyOf`, `Read`, `Count`).
- Accepted files (`AttachmentFiles` in `Application/Abstractions/Storage`): the extension picks the type and the first bytes must match (JPEG, PNG, WebP, GIF, `%PDF-`, ZIP for DOCX/XLSX/PPTX/ZIP, UTF-8 without NUL for TXT/MD). The declared content type is ignored; the stored one is canonical. File names lose any path and control characters and are cut to 255 characters (keeping the extension). 1 byte to 10 MB (`FileLimits`).
- Domain (`Freeqy.Domain.Files`): `ProjectResource` (`Kind` `Link`/`File`, title 200, description 1000, url 2000 http/https; check constraint `CK_ProjectResources_Kind`; hard delete), `TaskAttachment` (20 per task), `UploadedFile`, `FileLimits`, `FileErrors`, `ResourceErrors`, `AttachmentErrors`. `MessageAttachment` lives in `Freeqy.Domain.Messaging` under `Message.Attachments` (5 per message; `Conversation.Post` takes files, and the text may then be empty; `Message.Delete` clears them). Rules reuse `BoardScope`: members add (`CanChange`), the adder (while a member) or a manager edits/deletes, supervisors read only, Archived/Completed → 409 `Task.BoardReadOnly`.
- Quotas: 100 resources per project; 250 MB per project counting file resources, task attachments and attachments in the project's #general and channels (`MessageAttachment.ProjectId`); 250 MB per user for files sent in direct and team conversations. Checked before uploading (`CheckCanAdd`), so a refused file is never stored.
- Order in upload handlers: access and quota → file type from the bytes → upload → entity → save. A failed save deletes the just-uploaded files (`SaveOrDiscardAsync`). Deletes save first, then delete from storage (`DeleteQuietlyAsync` logs failures).
- `FileCleanupHandler`: `TaskDeleted` deletes the task's attachments; `ProjectDeleted` deletes the project's resources, task attachments and channel attachments (rows, then files; archived channels keep the messages without files).
- `ResourcesController` at `/api/v1` (`[Authorize]`; public outsiders 403, private outsiders 404):
  - `GET projects/{projectId}/resources?kind=` (newest first, plus `ResourceCount`/`MaxResources`, `UsedBytes`/`MaxBytes`, `CanAdd`), `GET resources/{resourceId}`, `POST projects/{projectId}/resources/links` (`title`, `url`, `description?`), `POST projects/{projectId}/resources/files` (multipart `file`, `title?` defaulting to the file name, `description?`), `PUT resources/{resourceId}` (`url` for links only, null keeps it; a file → 400 `Resource.NotALink`), `DELETE resources/{resourceId}`.
  - `GET/POST tasks/{taskId}/attachments` (multipart `file`), `DELETE tasks/{taskId}/attachments/{attachmentId}`. Task cards and details have `AttachmentCount`.
- Messages: `POST /api/v1/conversations/{conversationId}/messages/files` (multipart `files` 1-5, `content?`). `MessageResponse.Attachments` (each `{ id, file }`) is filled in message lists, send/edit responses and the `MessageReceived`/`MessageEdited` hub events; it's null only for `lastMessage` in conversation lists. Deleting a message deletes its files.
- Every file comes back as `FileDownloadResponse` (`fileName`, `contentType`, `sizeBytes`, `downloadUrl`, `downloadUrlExpiresAt`), signed for 1 hour (`FileLinks.Lifetime`) at read time. Links are never stored.
- Migration `InitialCreate` regenerated (new tables `ProjectResources`, `TaskAttachments`, `MessageAttachments`).
- Known gaps: the Cloudinary calls (raw authenticated upload, `DownloadPrivate`, raw delete) aren't exercised by tests (the fake replaces them); check one upload and download against a real account before launch. Quota checks can race under concurrent uploads (two uploads can pass together). No realtime board event when attachments change (clients reload the card). No image previews or thumbnails (images are stored raw). No virus scanning. Comments (task and milestone) take no files.

### Milestones, graduation projects, Supervisor (what was built, Phase 2.4)

- `ProjectType` (`Personal`/`Graduation`/`Freelance`, stored as text) on `Project`: set on create (default `Personal`), optional on update (`null` keeps it), shown in summaries and details, `?type=` filter on `GET /api/v1/projects`. Creating a `Graduation` project adds the 7 template milestones (Proposal, SRS, Design, Implementation, Documentation, Demo, Defense; no dates). Switching to Graduation later adds nothing.
- Supervisors (`Project` partial in `Freeqy.Domain/Projects/ProjectSupervisors.cs`): `ProjectSupervisor` (table `ProjectSupervisors`) and `SupervisorInvitation` (keyed by `NormalizedEmail`, upper-case like Identity, 14 days). Not members: `ProjectActor.IsSupervisor` with `Role` null, so they don't count toward the 30 members and get no chat, meetings or openings. `IsVisibleTo`/`VisibleTo` let them see private projects. Max 2, pending invitations included. Accepting needs the invited email confirmed on the account (an invitation for another email reads as 404) and refuses members (`Project.AlreadyMember`).
- Invitation email: `IEmailService.SendSupervisorInvitationAsync`, template `supervisor-invitation.html`, link `{App:FrontendUrl}/supervisor-invitations/{invitationId}` (the front end signs in or signs up, then calls accept). Registered and confirmed emails also get a `SupervisorInvitationReceived` notification (can't be turned off). Failures are logged.
- `BoardScope` now carries `Supervisors`; `CanRead` = members or supervisors, used by `BoardHost.Guard`, `CanViewBoard` (so supervisors join `/hubs/board`) and milestones. `CanChange` stays members only, so supervisors never edit tasks. `SupervisorRemoved` takes them out of the board group.
- Domain (`Freeqy.Domain.Milestones`): `Milestone` (hard delete; `Position`; `DueDate` as `DateOnly`; up to 10 `MilestoneDeliverable` links, http/https only), `MilestoneComment`. Status: `Planned` → `InProgress` → `Submitted` → `Approved` or `ChangesRequested` (comment required, also saved as a comment) → `Submitted` again; managers `Reopen` a Submitted/Approved one to `InProgress`. Managers create/edit/delete/start/submit/reopen; supervisors and managers review; members and supervisors read and comment; the author or a manager deletes a comment. Archived/Completed projects are read-only. 30 per project.
- `TaskItem.MilestoneId` (FK `SET NULL`, so deleting a milestone unlinks its tasks): `PUT /api/v1/tasks/{taskId}/milestone` (`milestoneId` null unlinks; must be the same project, `Milestone.NotInProject`), `?milestoneId=` filter on `GET projects/{projectId}/tasks`, `MilestoneId` on cards and details. Milestones show `TaskCount` and `DoneTaskCount`.
- `MilestonesController` at `/api/v1` (`[Authorize]`; public outsiders 403, private outsiders 404):
  - `GET/POST projects/{projectId}/milestones`, `GET/PUT/DELETE milestones/{milestoneId}` (PUT with `deliverables` null keeps them), `POST milestones/{milestoneId}/status` (`action`: `Start`/`Submit`/`Reopen`), `POST milestones/{milestoneId}/review` (`approve`, `comment`).
  - Comments: `GET/POST milestones/{milestoneId}/comments`, `DELETE milestones/{milestoneId}/comments/{commentId}`.
  - Supervisors: `GET projects/{projectId}/supervisors` (anyone who sees the project; pending invitations with emails for managers only), `POST projects/{projectId}/supervisors/invitations` (`email`), `DELETE projects/{projectId}/supervisors/invitations/{invitationId}`, `DELETE projects/{projectId}/supervisors/{userId}` (managers remove; a supervisor passes their own id to leave).
  - Invitee: `GET supervisor-invitations/mine`, `POST supervisor-invitations/{invitationId}/accept|decline`.
- Notifications: `SupervisorJoined` (managers), `MilestoneSubmitted` (supervisors and managers), `MilestoneReviewed` (managers and supervisors), `MilestoneDueSoon` (managers, once, `Tasks:ReminderHoursBefore` before the end of the due date; sent by `TaskReminderJob`, which now also runs `SendMilestoneRemindersCommand`; moving the date re-arms it). `Notification` has a new `MilestoneId`. Handled by `MilestoneNotificationsHandler`.
- Migration `InitialCreate` regenerated (new tables `Milestones`, `MilestoneDeliverables`, `MilestoneComments`, `ProjectSupervisors`, `SupervisorInvitations`; `Projects.Type`, `Tasks.MilestoneId`, `Notifications.MilestoneId`).
- Known gaps: no milestone reordering endpoint (template order and creation order only); no supervisor invitation reminder emails; an unconfirmed account can't sign in, so the `Project.EmailNotConfirmed` check only guards other sign-in paths.

### Tasks and Kanban (what was built, Phase 2.3)

- Domain (`Freeqy.Domain.Kanban`; not `Tasks`, to stay clear of `System.Threading.Tasks`): `TaskItem` (soft-deleted, query filter) with `TaskAssignee`, `TaskItemLabel` and `TaskChecklistItem` children; `TaskLabel` (per project, unique `NormalizedName`); `TaskComment` (hard delete). `BoardScope.ForProject` builds members/managers from `Project.ActorFor` (owning team's Owner/Admins count as Owners) and `IsReadOnly` for `Archived`/`Completed`. Enums `TaskItemStatus` (`Todo`/`InProgress`/`Review`/`Done`) and `TaskPriority` (`Low`/`Medium`/`High`/`Urgent`).
- Ordering: `Position` is a 0-based, contiguous index inside each column. Create appends to the column; `Move` inserts at the requested index (clamped to the end) and renumbers the source and target columns. Moving to Done sets `CompletedAt`; moving out clears it.
- `TasksController` at `/api/v1` (`[Authorize]`, members only; public outsiders 403, private outsiders 404):
  - `GET projects/{projectId}/board?assigneeId=&labelId=`: labels plus the four columns in board order (Done: first 100, with `TotalCount`), `IsReadOnly`, `CanManage`.
  - `GET projects/{projectId}/tasks?status=&assigneeId=&labelId=&search=` (paged), `GET tasks/mine?includeDone=` (assigned to the caller, soonest due first).
  - `POST projects/{projectId}/tasks` (status defaults to Todo, priority to Medium), `GET/PUT/DELETE tasks/{taskId}`, `POST tasks/{taskId}/move` (`status`, `position`), `PUT tasks/{taskId}/assignees`, `PUT tasks/{taskId}/labels`.
  - Checklist: `POST tasks/{taskId}/checklist`, `PUT/DELETE tasks/{taskId}/checklist/{itemId}`.
  - Comments: `GET/POST tasks/{taskId}/comments`, `PUT/DELETE tasks/{taskId}/comments/{commentId}`.
  - Labels: `GET/POST projects/{projectId}/labels`, `PUT/DELETE projects/{projectId}/labels/{labelId}` (deleting cascades the links off tasks).
- Limits: 500 open tasks per project (also checked when a Done task is reopened), 5 assignees, 10 labels per task, 30 labels per project, 50 checklist items, title 200, description 5000, comment 2000, checklist text 300.
- Mentions: `@username` (letters, digits, `.`, `_`, `-`; not inside emails) resolved against project members by `UserName`. Editing a comment notifies only newly mentioned members.
- Notifications (all can be turned off): `TaskAssigned` (users added to assignees), `TaskCommented` (assignees, except the mentioned ones), `TaskMentioned`, `TaskDueSoon` (assignees, once, `Tasks:ReminderHoursBefore` = 24h before `DueDate`, sent by `TaskReminderJob` every `Tasks:ReminderIntervalMinutes`; changing the due date re-arms it; skipped for Done tasks and Archived/Completed/deleted projects). `Notification` has a new `TaskId`.
- Realtime: `BoardHub` at `/hubs/board`. Clients call `JoinBoard(projectId)` (members only, else `HubException`) and `LeaveBoard`. Events: `TaskUpserted(card)`, `TaskMoved(projectId, taskId, status, position)`, `TaskDeleted`, `TaskCommentsChanged`, `LabelsChanged`, and `RemovedFromBoard` to a user who left. `BoardRealtimeHandler` pushes after save (best effort).
- Membership sync (`KanbanMembershipHandler`): `ProjectMemberLeft`, `TeamMemberLeft` and `TeamMemberRoleChanged` unassign people who are no longer project members and take them out of the board group.
- `DomainEventsInterceptor` now also publishes events of hard-deleted entities (taken in `SavingChanges`, since they are detached after saving; dropped if the save fails). Used by `TaskCommentDeleted`.
- Known gaps: no attachments (2.5); no activity entries (2.6); no per-item checklist reordering; board positions can tie under concurrent creates (ties break by `CreatedAt`, and the next move renumbers).

### Discovery and Matching (what was built, Phase 2.2)

- Full-Text Search: `docker/mssql-fts/Dockerfile` builds `mcr.microsoft.com/mssql/server:2022-latest` with `mssql-server-fts`. Used by `compose.yaml`, CI (`.github/workflows/ci.yml`), and `FreeqyApiFactory` (reuses `freeqy-mssql-fts:2022` when cached locally, or builds it automatically via Testcontainers; connects to `FreeqyTest` database because SQL Server forbids FTS in `master`). `FullTextSearchMigrationExtensions` creates catalog `FreeqyCatalog` and Full-Text indexes (`LANGUAGE 0`, `STOPLIST = OFF`, `CHANGE_TRACKING = AUTO`) on `Projects(Name, Description)`, `Teams(Name, Description)`, and `Openings(Title, Description)` using `suppressTransaction: true`. New B-tree indexes on `Users(University)`, `Users(EmailConfirmed, BlockedAt, Availability)`, `Teams(Visibility, CreatedAt)`, and `Projects(Visibility, Status, CreatedAt)`.
- `IFullTextSearch` (Application) → `SqlServerFullTextSearch` (Infrastructure): `FullTextQuery` tokenizes English/Arabic text into safe quoted prefix terms (`"word1*" AND "word2*"`, capped at 10 tokens, punctuation/operators stripped) and runs `CONTAINSTABLE` with a 3× boost on title/name over description, plus taking-requests openings for project/team searches and host name/description for opening searches. A guarded crawl-lag fallback (only active while `TableFulltextPendingChanges > 0` or actively populating, for rows written in the last 10s) keeps newly created rows immediately searchable.
- Expanded search (`SearchSort`: `Newest` / `Relevant`, defaulting to `Relevant` when `search` is set and `Newest` otherwise):
  - `GET /api/v1/projects` (`[AllowAnonymous]`): FTS `search`, `status`, `categoryId`, `technologyId`/`technologyIds`, `skillIds` (from taking-requests openings, non-archived), `university` (owner or any member, including owning team's Owner/Admins), `hasOpenings`, `teamId`, `ownerUserId`, `mine`, `sort`. Private projects never appear to outsiders.
  - `GET /api/v1/teams` (`[AllowAnonymous]`): FTS `search`, `skillIds`, `university`, `hasOpenings`, `mine`, `sort`. Private teams stay hidden unless `mine=true`.
  - `GET /api/v1/openings`, `GET /api/v1/openings/{id}`, `GET /api/v1/projects/{id}/openings`, `GET /api/v1/teams/{id}/openings`: now `[AllowAnonymous]` for public hosts (private hosts still return 404; `myRequest`/`pendingRequestCount` null and `canManage` false when anonymous). `GET /api/v1/openings` adds FTS `search`, `skillIds`, `categoryId`, `university`, `sort`.
  - `GET /api/v1/users` (`[Authorize]`): excludes `NotLookingForProjects` by default unless `availability` is passed explicitly; adds `skillIds` (approved skills only) and `faculty`.
- `DiscoveryController` (`[Authorize]`):
  - `GET /api/v1/discovery/projects`: recommended public `Planning`/`Active` projects matching the caller's approved skills (`categoryId`, `technologyId`, `sameUniversity`, paginated). Excludes projects the caller is already in (or manages via team), has a pending join request on, or has a pending invitation to. Empty when caller has no approved skills.
  - `GET /api/v1/discovery/openings`: recommended taking-requests openings across public projects and teams (`hostType`, `categoryId`, `sameUniversity`, paginated).
  - `GET /api/v1/openings/{openingId}/suggested-members`, `GET /api/v1/projects/{projectId}/suggested-members`, `GET /api/v1/teams/{teamId}/suggested-members`: managers only (private outsiders → 404, non-managers → 403). Matches approved candidate skills against the opening (or all taking-requests openings of the project/team). Excludes current members (incl. owning team Owner/Admins), users with a pending join request or pending invitation on the host, blocked/unconfirmed users, and `NotLookingForProjects`. Optional filters: `sameUniversity`, `sameFaculty`, `university`, `faculty`, `availability`. Never exposes email or phone.
- Scoring (`MatchingScore`): `matched * 20 + (matched * 30) / required` (for projects: best opening score + `+5` per extra matched skill across other openings, capped at 5), plus `+15` for same university, `+10` for same faculty (only when university also matches), and `+10` for `Available` candidates over `Busy`. Sorted by score descending, then matched count, then newest.
- Known gaps: no track matching yet (projects/openings don't carry a track); no AI/semantic ranking (intentional for 2.2).

### Openings and Join Requests (what was built, Phase 2.1)

- Domain (`Freeqy.Domain.Openings`): `Opening` (aggregate, never deleted) with `OpeningSkill` and `JoinRequest`. Belongs to a project or a team (`ProjectId`/`TeamId`, check constraint `CK_Openings_Host`). `Title` (100), optional `Description` (2000), `Seats` 1-10, `FilledSeats`, `Status` `Open`/`Filled`/`Closed`, optional `ClosesAt` (UTC), `ClosedAt`. Requests: `Pending`, `Accepted`, `Rejected`, `Withdrawn`, with optional `Message` (1000) and `RejectionReason` (500). A filtered unique index keeps one pending request per user and opening.
- Access: `OpeningScope.ForProject(project, team)` (from `Project.ActorFor`) and `OpeningScope.ForTeam(team)` (`Team.CanManage`) give members, managers, visibility and the join blockers. Handlers use `OpeningHost.Guard`: anyone who can see the host passes (public outsiders see and apply), private outsiders get 404 (`Project.NotFound`/`Team.NotFound` on host routes, `Opening.NotFound` on `/openings/{id}`, `JoinRequest.NotFound` on request routes). Managing as a non-manager → 403 `Opening.NotAllowed`.
- Rules: managers create (at most 20 Open/Filled openings per host, `Opening.TooManyActive`), edit, close (pending requests rejected) and reopen (`Opening.Expired` if `closesAt` passed). Seats can't go below the filled ones (`Opening.SeatsBelowFilled`); filling the last seat makes it `Filled` and rejects the other pending requests; raising seats makes it `Open` again. Skills: 1-10, new ones must be approved and active (`Opening.SkillNotFound`); merging a skill moves opening skills too. Archived projects take no new openings or members (`Project.Archived`).
- Applying: `Opening.AlreadyMember` (including the owning team's Owner/Admins), `Opening.NotOpen` (filled, closed, past `closesAt`), `Opening.AlreadyApplied`, `Project.Full`/`Team.Full`, `Team.TooManyMemberships` (5 teams). The same limits are checked again on accept. Pending requests can still be accepted after `closesAt`.
- Joining: `Project.AddMemberFromRequest` / `Team.AddMemberFromRequest` add the applicant as `Member` and raise `ProjectMemberJoined`/`TeamMemberJoined`. These events now carry `AddedById` (the inviter or the accepting manager) plus `InvitationId?` and `JoinRequestId?` (exactly one set), so Messaging sync, Meetings and Notifications work for both ways in.
- `OpeningsController`: `GET/POST /api/v1/projects/{projectId}/openings`, `GET/POST /api/v1/teams/{teamId}/openings` (lists: taking requests by default, `includeClosed=true` for all), `GET /api/v1/openings` (browse: public, non-archived hosts, taking requests; `search`, `skillId`, `hostType`), `GET/PUT /api/v1/openings/{id}`, `POST {id}/close`, `POST {id}/reopen`, `POST {id}/requests` (`{ message? }`, 201), `GET {id}/requests` (managers, `status`, default Pending), `GET /api/v1/openings/requests/mine`, `POST /api/v1/openings/requests/{requestId}/accept|reject|withdraw` (reject takes `{ reason? }`). All routes need auth. Responses carry `myRequest` (the caller's latest request) and, for managers, `pendingRequestCount`.
- Domain events `JoinRequestCreated`, `JoinRequestRejected` (with `RejectedById` null for automatic rejections) → `NotificationEventsHandler` → new `NotificationType`s `JoinRequestReceived` (to managers), `JoinRequestAccepted` (to the applicant, from the join event), `JoinRequestRejected` (to the applicant). All three can be turned off. `Notification` has new `OpeningId` and `JoinRequestId`.
- `OpeningHostHandler`: `ProjectDeleted`/`TeamDeleted` close the host's openings and reject pending requests ("The project was deleted."), which notifies the applicants. Failures are logged.
- Known gaps: withdrawing notifies nobody; openings of a project moved to a team stay with the project; no "matching" score yet (2.2); browse needs a signed-in user.

### Meetings (what was built)

- Domain (`Freeqy.Domain.Meetings`): `Meeting` (aggregate, never deleted) with `MeetingAttendee`. Belongs to a project or a team (`ProjectId`/`TeamId`, check constraint `CK_Meetings_Host`). `StartsAt` (UTC), `DurationMinutes` (15-480), stored `EndsAt`, `LocationType` `Online` (link required, http/https) or `InPerson` (location required), `Status` `Scheduled`/`Cancelled`, `ReminderSentAt`. Attendee answers: `Pending`, `Accepted`, `Declined`, `Tentative`.
- Access: `MeetingScope.ForProject(project, team)` (built from `Project.ActorFor`) and `MeetingScope.ForTeam(team)` (`Team.CanManage`) give the members and managers. Managers schedule; the organizer (while still a member) or any manager edits and cancels; only attendees answer. Members who aren't invited still see the meeting. Outsiders: public project/team → 403 `Meeting.NotAllowed`, private → 404 (`Project.NotFound`/`Team.NotFound` on the list/schedule routes, `Meeting.NotFound` on `/meetings/{id}`). Handlers use `MeetingHost.Guard`.
- Started or cancelled meetings are read-only (409 `Meeting.AlreadyStarted` / `Meeting.Cancelled`). Start in the past → 400 `Meeting.StartsInPast`; attendee who isn't a member → 400 `Meeting.AttendeeNotMember`; a non-attendee answering → 403 `Meeting.NotAttendee`.
- `MeetingsController`: `GET/POST /api/v1/projects/{projectId}/meetings`, `GET/POST /api/v1/teams/{teamId}/meetings`, `GET /api/v1/meetings/mine`, `GET/PUT /api/v1/meetings/{id}`, `POST /api/v1/meetings/{id}/cancel`, `PUT /api/v1/meetings/{id}/response` (`{ response }`). Lists are paginated, soonest first, by default meetings that haven't ended; `from`/`to` pick another window, `includeCancelled=true` adds cancelled ones. `startsAt` is sent with an offset or `Z` and always returned in UTC (`Z`, via a value converter).
- Domain events `MeetingScheduled`, `MeetingUpdated`, `MeetingCancelled`, `MeetingReminderDue` → `NotificationEventsHandler` → new `NotificationType`s `MeetingScheduled`, `MeetingUpdated`, `MeetingCancelled`, `MeetingReminder` (all can be turned off). `Notification` has a new `MeetingId`. Text says the time in UTC; clients load the meeting for local time.
- Reminders: `SendMeetingRemindersCommand` marks meetings starting within `ReminderMinutesBefore` (15) and raises `MeetingReminderDue` (attendees who didn't decline). `MeetingReminderJob` (Infrastructure) runs it every `ReminderIntervalMinutes` (1). Settings under `Meetings`; integration tests set `RemindersEnabled=false` and call the command.
- `MeetingMembershipHandler` (`MeetingSync`): `ProjectDeleted`/`TeamDeleted` cancel meetings that haven't ended, with no notification; `ProjectMemberLeft`, `TeamMemberLeft` and `TeamMemberRoleChanged` take people who are no longer members out of upcoming meetings (team changes also reach the team's projects). Failures are logged.
- Not ported from the legacy module: `GET project/{id}/upcoming` (the default list is upcoming) and hard delete. Known gaps: no recurrence, no calendar export (.ics), removed attendees aren't notified, no email reminders.

### Notifications (what was built)

- Domain (`Freeqy.Domain.Notifications`): `Notification` (recipient, `NotificationType`, actor, linked `TeamId`/`ProjectId`/`ConversationId`/`InvitationId`, title/body written at creation, `Count`, `CreatedAt`, `OccurredAt`, `ReadAt`) and `NotificationPreference` (one row per type the user changed; no row = on). `NotificationTypes.CanBeDisabled` is false for the two invitation types.
- Sources: `NotificationEventsHandler` handles `TeamInvitationCreated`, `TeamInvitationDeclined`, `TeamMemberJoined`, `TeamMemberLeft` (removals only), `TeamMemberRoleChanged`, `TeamDeleted`, the same six for projects (`ProjectInvitationCreated`, `ProjectInvitationDeclined`, `ProjectMemberJoined`, `ProjectMemberLeft`, `ProjectMemberRoleChanged`, `ProjectDeleted`), `ProjectMovedToTeam`, `MessagePosted` and `ConversationRead` (reading a conversation reads its message notification), plus `JoinRequestCreated` and `JoinRequestRejected` since 2.1 (see Openings), and `TaskAssigned`, `TaskCommentPosted`, `TaskCommentEdited` and `TaskDueSoon` since 2.3 (see Tasks and Kanban). Failures are logged, not thrown.
- Domain event changes: `TeamMemberJoined`/`ProjectMemberJoined` carry `InvitationId` and `InvitedById`; `*MemberLeft` carry `RemovedById` (null when the user left); `TeamMemberRoleChanged` carries `ChangedById`; `TeamDeleted`/`ProjectDeleted` carry `DeletedById` and `MemberIds` (memberships are hard-deleted with them). New: `TeamInvitationDeclined`, `ProjectInvitationDeclined`, `ProjectMemberRoleChanged`.
- `NotificationDispatcher` (Application) creates, saves and pushes. It never notifies the actor, skips users who turned the type off, and on a failed save removes its unsaved rows from the shared DbContext. `SendForConversationAsync` keeps one unread `NewMessage` notification per recipient and conversation (`Repeat` bumps `Count`, body and `OccurredAt`).
- `NotificationsController` at `/api/v1/notifications`: `GET` (paginated, `unreadOnly`, latest `OccurredAt` first), `GET unread-count`, `POST {id}/read`, `POST read-all`, `DELETE {id}`, `DELETE` (read ones; `?all=true` for all), `GET/PUT preferences` (PUT takes `{ preferences: [{ type, enabled }] }`, partial). Someone else's notification → 404; turning off an invitation type → 403 `Notification.CannotDisable`, nothing saved.
- SignalR: `NotificationsHub` at `/hubs/notifications` (`[Authorize]`, push only). Server events to `Clients.User`: `NotificationReceived(notification)` (again with the same id when a message notification changes) and `UnreadCountChanged(count)` (also after read/delete, for other devices). `SignalRNotificationPusher` implements `INotificationPusher`.
- Cleanup: `DeleteExpiredNotificationsCommand` deletes read notifications `ReadRetentionDays` (30) after reading and any notification `RetentionDays` (90) after creation. `NotificationCleanupJob` (Infrastructure, `BackgroundJobs/`) runs it every `CleanupIntervalMinutes` (60). Settings under `Notifications` in appsettings; integration tests set `CleanupEnabled=false` and call the command themselves.
- Known gaps: no email channel (Phase 3 email templates), no per-conversation mute, invitation expiry and cancellation don't notify, text is English and stored at creation (renamed teams/projects keep the old name in old notifications).

### Messaging (what was built)

- Domain (`Freeqy.Domain.Messaging`): `Conversation` (aggregate) with `ConversationParticipant`, and `Message` kept outside the aggregate. `ConversationType`: `Direct`, `Team`, `Project` (#general), `Channel` (public or private).
- Participants are never deleted: leaving sets `LeftAt`, which makes the conversation read-only for them and limits their history (and unread count) to messages sent up to then. Rejoining clears it and restores the full history. Read state is `LastReadAt` per participant (starts at the join time).
- Membership sync: `ConversationSync` recomputes participants from team/project membership, so it is idempotent. `ConversationMembershipHandler` runs it on `TeamCreated`, `TeamMemberJoined`, `TeamMemberLeft`, `TeamMemberRoleChanged`, `TeamDeleted`, `ProjectCreated`, `ProjectMemberJoined`, `ProjectMemberLeft`, `ProjectMovedToTeam`, `ProjectDeleted` (the ones without "Joined"/"MovedToTeam" are new in this module). Team changes also resync the team's projects (team Owner/Admins are project participants). A failed sync is logged, not thrown (the membership change is already committed); `GET teams/{id}/conversation` and `GET projects/{id}/channels` run the sync too, which repairs drift.
- These are the first domain event handlers: they run inside `DomainEventsInterceptor` after the first `SaveChanges`, on the same scoped DbContext, and call `SaveChanges` again.
- `ConversationsController` at `/api/v1/conversations`: `GET` (mine, paginated, `type` filter, unread count + last message), `GET {id}`, `POST direct` (get-or-create, unique `DirectKey`), `POST {id}/read`, `GET {id}/messages?before=&limit=` (newest page first, items oldest first, `nextBefore` cursor), `POST {id}/messages`, `PUT/DELETE {id}/messages/{messageId}`. Plus `GET /api/v1/teams/{teamId}/conversation`.
- `ProjectChannelsController` at `/api/v1/projects/{projectId}/channels`: `GET`, `POST` (Owner/Lead; max 20 live channels; names unique among live channels, `general` reserved; spaces become dashes), `PUT {channelId}`, `POST {channelId}/archive` (frees the name), `POST {channelId}/members`, `DELETE {channelId}/members/{userId}` (private channels; members can remove themselves).
- Errors: not a participant → 404; read-only (left or archived) → 403 `Conversation.ReadOnly`; someone else's message → 403; after 15 minutes → 409 `Message.EditWindowClosed`. Project/team outsiders follow the module rules (private → 404, public → 403).
- SignalR: `ChatHub` at `/hubs/chat` (`[Authorize]`, token via `access_token` query on `/hubs`). `SubClaimUserIdProvider` uses `sub`. Client methods: `JoinConversation`, `LeaveConversation`, `Typing` (active participants only, else `HubException`). Server events: `MessageReceived`, `MessageEdited`, `MessageDeleted`, `ConversationRead`, `UserTyping` (to the group), `AddedToConversation`, `RemovedFromConversation` (to the user). Messages are sent through REST, not the hub. `SignalRChatNotifier` implements `IChatNotifier`; `ChatConnections` tracks connections per user in memory to take removed participants out of groups (single instance only; scale-out needs a backplane).
- Known gaps: no attachments (Phase 2.5), no user-to-user block (Phase 3). `Messages.SenderId` has no cascade, so a user with messages can't be hard-deleted (account deletion is Phase 3).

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
- Domain events `ProjectInvitationCreated`, `ProjectMemberJoined`, `ProjectMovedToTeam` feed the Notifications module. Users also join through Openings (2.1).
- Known gap: a public project owned by a private team shows the team's name and id in `owner`.
- Not built: project images/showcase (Phase 3), legacy timeline/history endpoints (dropped with `UserProjectHistory`).

### Teams (what was built)

- Domain: `Team` (aggregate, soft-deletable) with `TeamMember` and `TeamInvitation`. All rules live on `Team`: `Invite`, `Accept`, `Decline`, `CancelInvitation`, `ChangeRole`, `TransferOwnership`, `RemoveMember`, `Leave`, `Delete`, plus `CanManage(userId)` and `IsVisibleTo(userId)` for the Projects module to reuse.
- Limits: 50 members per team; a user is in at most 5 teams and owns at most 3 (checked in handlers through `TeamQueries.MembershipCountAsync` / `OwnedCountAsync`, counting live teams only). Invitations expire after 14 days. Team names are unique among live teams.
- Roles: Owner does everything; Admin edits the team, invites Members, removes Members and cancels invitations; only the Owner invites or promotes Admins, transfers ownership (old owner becomes Admin) and deletes. The Owner can't leave.
- Private teams return 404 (never 403) to non-members (`TeamResults.HideFrom`).
- `TeamsController` at `/api/v1/teams`: `GET` (public list, `?mine=true` for mine), `GET {id}`, `POST`, `PUT {id}`, `DELETE {id}`, `PUT {id}/members/{userId}/role`, `DELETE {id}/members/{userId}`, `POST {id}/leave`, `POST {id}/transfer-ownership`, `GET/POST {id}/invitations`, `DELETE {id}/invitations/{invitationId}`, `GET invitations/mine`, `POST invitations/{id}/accept|decline`.
- Domain events `TeamInvitationCreated` and `TeamMemberJoined` feed the Notifications module.
- Deleting a team soft-deletes it and hard-deletes its members and invitations. It is refused (409 `Team.HasProjects`) while the team owns live projects.
- Not built: team avatar/banner (can reuse `IFileStorage`). Join requests are in the Openings module (2.1).

## Decisions for Deploy (Phase 3.5, answered 2026-12-21)

1. Workflow: one branch `feat/phase-3.5-deploy` and one PR. Nothing is deployed to a real server and no credentials are entered without the owner's explicit approval; the owner creates the server, the DNS records, the GitHub environments and every secret.
2. Hosting: one Linux VPS (Hetzner, DigitalOcean or similar) running everything with docker compose: the API, SQL Server with Full-Text Search (our `mssql-fts` image), the nightly backup service and the reverse proxy.
3. Registry: GitHub Container Registry (`ghcr.io/freeqy-platform/...`), pushed with `GITHUB_TOKEN`; the API image and the `mssql-fts` image are both published there (the server never builds).
4. Environments and CD: every merge to `main` that passes CI deploys to staging automatically; production deploys the same image tag only after the owner approves (GitHub Environments with a required reviewer). A manual `workflow_dispatch` can redeploy a chosen tag.
5. TLS and proxy: Caddy in compose, automatic Let's Encrypt certificates, WebSockets for SignalR, forwarding headers to the API over a private Docker network (the API trusts only that network, not `TrustAll`).
6. Secrets: GitHub Environment secrets per environment (staging, production); the deploy job writes them to an env file on the server (mode 600). Nothing goes in the repo.
7. Servers: one VPS with two separate compose stacks (staging and production: separate databases, volumes and domains such as `staging-api.<domain>` and `api.<domain>`), behind one shared Caddy.
8. Deploy job: SSH from GitHub Actions with a dedicated deploy user and key (and a pinned `known_hosts`); the server-side script pulls the image, restarts, checks `/health/ready` and rolls back to the previous image when the check fails.
9. Migrations: still applied on startup (`Database__MigrateOnStartup=true`), with a database backup taken by the deploy script before the image is switched.

## Decisions for Production readiness (Phase 3.4, answered 2026-12-21)

1. Workflow: PR #49 (Phase 3.3) was merged first; 3.4 is on `feat/phase-3.4-production-readiness` from `main`, with its own PR.
2. Security headers and HTTPS: `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`, a `Permissions-Policy` that turns features off, and a strict CSP for the API (`default-src 'none'; frame-ancestors 'none'`; Swagger is exempt in Development). HSTS for one year with `includeSubDomains` in Production. The API runs behind a reverse proxy that terminates TLS, so `ForwardedHeaders` (X-Forwarded-For/Proto) is enabled from config (known proxies/networks), and rate limits read the real client IP.
3. Monitoring: OpenTelemetry traces and metrics (ASP.NET Core, HttpClient, EF Core, runtime) with an OTLP exporter set from config (off when no endpoint). Serilog also writes to Seq when `Seq:ServerUrl` is set; Seq runs as an optional service in compose. Health checks: `/health` (liveness) and `/health/ready` (database). A correlation id is in every log line and returned in a response header.
4. Emails: one shared layout for every email (text logo, button, footer) with a plain-text version next to the HTML. Emails: confirmation, reset password, supervisor invitation (existing), plus welcome after confirming, password changed, account deletion requested/cancelled/completed, and account blocked by an admin. English only for now. No email copies of in-app notifications.
5. Terms and privacy: `LegalDocument` (Terms or Privacy, version, markdown content and/or URL, published at) published by admins, and `LegalAcceptance` (user, document, version, accepted at, IP). Registering requires `acceptTerms` (accepts the current Terms and Privacy). When a new version is published, `GET users/me` returns `mustAcceptTerms` and the client asks; the API isn't locked. `GET legal/terms` and `GET legal/privacy` are anonymous.
6. Account deletion: requested with the password (or an email confirmation code for OAuth-only accounts), with a 14-day grace period that signing in and cancelling undoes; then a background job runs it. Deleted: profile, photos and banner, skills, education, certificates, social links, refresh tokens, notifications and preferences, blocks (both ways), endorsements written by or about them, pending join requests and invitations, portfolio settings. Anonymized as "Deleted user": messages, activity entries, tasks and comments, files they uploaded to projects, meetings they organized, reports they filed. Projects and teams they own must be moved, handed over or deleted first (409). Reports about them stay for the admins.
7. Account export: `GET users/me/export` returns a JSON file right away: profile, memberships, assigned tasks, their own messages (not other people's), endorsements, their activity, reports they filed, blocks and terms acceptances. Files as signed links. Once an hour per user.
8. Backups: the real setup is chosen with the hosting in 3.5. Now: backup/restore scripts (`BACKUP DATABASE` to a dated `.bak` with `sqlcmd`), an optional compose service that runs it daily and keeps 7 copies, and `docs/operations.md` with the steps and a restore drill.
9. Secrets: every secret comes from environment variables (a `.env` on the server or the host's secret store, chosen in 3.5). In Production the API refuses to start when one is missing (`Jwt:Key`, database, Cloudinary, SMTP, `App:FrontendUrl`, `Cors:AllowedOrigins`).

## Decisions for Moderation and Trust (Phase 3.3, answered 2026-12-21)

1. Workflow: PR #48 (Phase 3.2) was merged first; 3.3 is on `feat/phase-3.3-moderation-trust` from `main`, with its own PR.
2. What can be reported: users, projects, teams, messages, endorsements and showcases. The reporter must be able to see the thing (a message in a conversation they are in, a public project or one they belong to, and so on).
3. Reasons are fixed: `Spam`, `Harassment`, `Inappropriate`, `Impersonation`, `Scam`, `Other` (details up to 1000 characters, required with `Other`). Statuses: `Open` → `InReview` → `Resolved` or `Dismissed`. One open report per reporter per target.
4. Blocking between users is mutual and full: neither can start a DM (an existing DM becomes read-only), no team or project invitations between them, no endorsements either way, they don't see each other in search, suggested members or public profiles/portfolios (404), and the blocked user can't send a join request to an opening the blocker manages. People who share a project stay members, and group chats work as before. Up to 500 blocks per user.
5. When a block is made: pending invitations between them are cancelled, pending join requests from the blocked user on openings the blocker manages are rejected quietly, pending endorsements between them are deleted, and accepted endorsements between them are hidden from portfolios while the block lasts. Shared memberships aren't touched. The blocked user isn't notified.
6. Admin actions on a report: `Resolve` with an action (`None`, `RemoveContent`, `BlockUser`) or `Dismiss`, plus an internal note. `RemoveContent`: a message is deleted, an endorsement is deleted, a showcase is unpublished, a project or team is suspended (hidden from search and public pages, members see it read-only, an admin can unsuspend). Every open report on the same target is closed together. The reporter gets a `ReportResolved` notification, and the content's owner gets `ContentRemoved`. Admins only (no Moderator role).
7. Admin dashboard: `GET admin/stats` (users: total, confirmed, blocked, new in the last 7 and 30 days; projects by status; teams; open openings; open reports; pending skills; sign-ups per day for the last 30 days), user management (`GET admin/users` with search by name, username or email and filters blocked/confirmed/role, `GET admin/users/{id}` with email and the number of reports against them; block/unblock already exist; emails are shown to admins only), and the reports queue (`GET admin/reports` filtered by status, target type and reason, grouped by target with a report count, `GET admin/reports/{id}` with a snapshot of the content taken when it was reported). No separate suspensions list (unsuspend endpoints only).
8. Rate limits: keep `authentication` (10/min per IP) and the global limit (120/min per user). Add, per user and all in config: reports 10/hour, sending messages 30/min, starting a new DM 20/hour, file uploads 30/hour, invitations, join requests and endorsements 30/hour, anonymous public search 60/min per IP. A 429 comes with `Retry-After` and ProblemDetails.

## Decisions for Endorsements and Showcase (Phase 3.2, answered 2026-12-21)

1. Workflow: PR #47 (Phase 3.1) was merged first; 3.2 is on `feat/phase-3.2-endorsements-showcase` from `main`, with its own PR.

Endorsements:

2. Who writes: a project manager (Owner/Lead, including the owning team's Owner/Admins) or a supervisor, while they are still in the project. The endorsed user is or was a member of the same project (current membership, or a `MemberLeft`/`MemberRemoved` entry in the log). Nobody endorses themselves.
3. Attached to one project, with text plus up to 3 skills from the catalog (approved and active).
4. Approval first: a new endorsement is `Pending`; the endorsed user accepts (shown) or declines. They can hide an accepted one later and show it again.
5. Projects: Active or Completed, public or private. Endorsements on a private project are never shown publicly (only to the writer and the endorsed user) and never appear on the public portfolio.
6. Text 20 to 1000 characters. One endorsement per writer, per endorsed user, per project.
7. The writer edits it (it goes back to `Pending` for re-approval) or deletes it at any time. Leaving the project keeps it. A blocked writer's endorsements are hidden (not deleted) while they are blocked.
8. Display: accepted ones show on the portfolio, under each project and in a full list; the public profile gets an endorsement count. Notifications: `EndorsementReceived` to the endorsed user, `EndorsementAccepted` back to the writer.

Showcase:

9. Managers can draft a showcase on any project, but it is public only when the project is Public and Completed and the showcase is Published.
10. Editors: project Owner/Lead (including the owning team's Owner/Admins). Members and supervisors read only.
11. Images: public Cloudinary uploads (the page is public), like profile photos: JPEG/PNG/WebP up to 5 MB each, checked by signature, resized to 1600px. Up to 8 per showcase, ordered, one marked as cover, optional caption.
12. Links: optional `demoUrl` and `repoUrl`, plus up to 5 extra links (label + url, e.g. a video or Figma). http/https only, no domain checks.
13. Text: its own summary (up to 300 characters) and a long markdown body (up to 10,000), stored as text and rendered by the client. The project's description is unchanged.
14. Page: `GET /api/v1/projects/{id}/showcase`, anonymous. Shows the members (current, and former ones from the log) with their roles and contribution counts from the activity log, plus technologies. No email or phone. Members with a private portfolio or a blocked account are left out.
15. Project changes: not Completed or not Public → the public page gives 404, but the showcase is kept and comes back when the project qualifies again. Project deleted → the showcase and its Cloudinary images are deleted.
16. The portfolio links to it: each portfolio project gets `hasShowcase` and the cover image URL when its showcase is live.

## Decisions for Public Portfolio (Phase 3.1, answered 2026-12-20)

1. Workflow: PR #46 (Phase 2.6) was merged first; 3.1 is on `feat/phase-3.1-portfolio` from `main`, with its own PR. Phase 3 is split into five sub-phases (see "Phase 3 order").
2. Address and access: the portfolio is identified by the username (no separate slug), `GET /api/v1/portfolio/{userName}`, anonymous. Renaming the username changes the link.
3. Projects shown: only Public, not deleted projects with status Active or Completed, where the user is a member or was one and left (from the activity log). The user can hide any project from their portfolio.
4. Contribution per project, counted from `ActivityEntries` (not from the live tables): tasks completed (`TaskCompleted` by the user), tasks created (`TaskCreated` by the user), milestones submitted (`MilestoneSubmitted` by the user) and approved (approved review on a milestone the user submitted), and total activity (all entries by the user; a merged `TaskMoved` counts once, not by `Count`).
5. Role: the current membership role, or for people who left, the last role from the activity log (`MemberJoined` / `MemberRoleChanged`).
6. Technologies: the distinct technologies of the projects on the portfolio, with how many of them use each. Profile skills stay on the profile.
7. Supervised projects appear in a separate list with role Supervisor and the number of milestones they reviewed (no task counts).
8. Edge cases: a blocked account's portfolio returns 404; a public project owned by a private team shows no team name or id; the owner's own view (`GET /api/v1/users/me/portfolio`, so a username like `me` can't clash with the public route) returns everything, hidden projects included with a flag, so the user can manage them; a setting makes the whole portfolio private (404 to everyone else).
9. Never shown: email, phone, private projects or teams, deleted projects.

## Decisions for Activity Log (Phase 2.6, answered 2026-12-20)

1. Workflow: PR #45 (Phase 2.5) was merged first; 2.6 is on a new branch, `feat/phase-2.6-activity-log`, from `main`, with its own PR.
2. Events logged per project: tasks (created, moved between columns, done, deleted; not small edits, labels or comments), members and supervisors (joined, left or removed, role changed, supervisor joined or left, project moved to a team), milestones (created, started, submitted, approved or changes requested, reopened), the project itself (status changed, details edited), resources (added, deleted) and meetings (scheduled, cancelled). Missing domain events are added for these.
3. Scope: one log per project, plus a personal feed (`activity/mine`) that merges the projects the user is in. Teams have no log of their own.
4. Who sees it: project members (including the owning team's Owner/Admins) and supervisors only, like the board. Outsiders: public project → 403, private → 404.
5. Not shown on public profiles or the portfolio yet (Phase 3 builds that from this data).
6. Retention: kept forever, no cleanup job.
7. Realtime: a new `ActivityAdded` event on `/hubs/board`, to the project's group.
8. Grouping: when the same person moves the same task again within 10 minutes, the existing entry is updated (latest status, count) instead of adding one. Every other event is its own entry.
9. Deleting a project (soft delete) keeps its entries in the database but hides them from every feed.

## Decisions for Resources and Files (Phase 2.5, answered 2026-12-14)

1. Workflow: PR #44 (Phase 2.4) was merged first; 2.5 is on a new branch, `feat/phase-2.5-resources`, from `main`, with its own PR.
2. Scope: project resources (links and files on Cloudinary), file attachments on tasks, and file attachments on messages, all in 2.5 with the same type and size rules.
3. Allowed files: images (JPEG, PNG, WebP, GIF), PDF, Office (DOCX, XLSX, PPTX), text (TXT, MD) and ZIP. Up to 10 MB per file (the raw-file limit of Cloudinary's free plan). The type is checked from the file's bytes (signature), not only the extension or the declared content type.
4. Permissions: any project member (including the owning team's Owner/Admins) adds a resource or attaches a file; the person who added it or a project manager (Owner/Lead) edits or deletes it.
5. Limits per project: 100 resources (links and files), and 250 MB of stored files in total (resources, task attachments and attachments in the project's channels).
6. Deleting a project deletes its files from Cloudinary. Archived and Completed projects keep their files readable but read-only (no adding or deleting, 409), like the board.
7. Supervisors read and download the resources and task attachments (even in a private project) but never add or delete. They aren't in the project's chat, so they don't see message attachments.
8. Access to the files: uploaded to Cloudinary as `authenticated` (not public). The API returns a signed download link that expires (1 hour), only to callers who can see the item. Links are never stored.

Smaller choices made while building (not asked): files in direct and team conversations belong to no project, so they count toward a 250 MB quota per sender; message attachments follow the conversation's rules (participants read them; an archived project's channels aren't locked by the project status); up to 5 files per message and 20 per task; deleting a task or a message deletes its files; all files are stored as raw (no image resizing or previews); the title of a file resource defaults to its name; resources are hard-deleted.



1. Supervisor: project managers invite by email, even when nobody has registered that email yet. The email carries a link; the person signs up (or in) with that email, confirms it, and accepts. A supervisor reads everything in the project (even a private one), comments on milestones and approves them, but never edits tasks.
2. `ProjectType`: `Graduation` / `Personal` / `Freelance`, chosen at creation (default `Personal`) and changeable later by managers. Creating a `Graduation` project adds 7 template milestones (Proposal, SRS, Design, Implementation, Documentation, Demo, Defense) without dates; managers edit or delete them. Switching to `Graduation` later doesn't add the template.
3. Milestone approval: `Planned` → `InProgress` → `Submitted` → `Approved` or `ChangesRequested` (with a comment). Supervisors and project managers can both approve or request changes.
4. Workflow: Phase 2.3 (PR #43) was merged first; 2.4 is on a new branch, `feat/phase-2.4-milestones`, with its own PR.

Smaller choices made while building (not asked): supervisors aren't project members (they don't count toward the 30-member limit and don't join chat, meetings or openings); at most 2 supervisors (plus pending invitations) per project; invitations expire after 14 days and are accepted in-app by a signed-in user whose confirmed email matches; supervisors can leave and managers can remove them; deliverables are links (up to 10 per milestone); 30 milestones per project; tasks can be linked to one milestone; Archived/Completed projects make milestones read-only.

## Decisions for Tasks and Kanban (Phase 2.3, answered 2026-12-14)

1. One board per project. Teams have no board of their own; they work through their projects.
2. Any project member (including the owning team's Owner/Admins) creates, edits and moves tasks. Deleting a task is for its creator or a project manager (Owner/Lead).
3. Fixed columns: `Todo`, `InProgress`, `Review`, `Done`. Labels (name + color) are per project and managed by project managers.
4. Realtime: a new hub `/hubs/board` with one group per project (members only). Notifications: assigned to a task, a comment on a task you're assigned to, an @mention in a comment, and a reminder one day before `DueDate` from a background job.
5. Up to 5 assignees per task, project members only. Leaving or being removed from the project unassigns the user from its tasks. At most 500 open (not `Done`) tasks per project.
6. `Archived` and `Completed` projects make the board read-only: reads work, every change returns 409.
7. Comments: text up to 2000 chars; the author edits; the author or a manager deletes. @mentions of project members send a notification. Checklist items: text + done, up to 50 per task, no assignee per item.
8. Linking a task to a Milestone waits for 2.4 (when `Milestone` exists). Deleting a task is a soft delete (`ISoftDeletable`), for the Activity Log in 2.6.

## Decisions for Discovery and Matching (Phase 2.2, answered 2026-12-06)

1. Full-Text Search now: use SQL Server Full-Text Search (`mssql-server-fts`) from the start with a custom SQL Server 2022 FTS Docker image (used by `compose.yaml` and Testcontainers), neutral language (`LANGUAGE 0`) + `STOPLIST = OFF` so both English and Arabic (and short tech terms like Go/C/R) work cleanly.
2. Search endpoints and filters: expand `GET /api/v1/projects`, `GET /api/v1/teams`, and `GET /api/v1/openings` with Full-Text search (covering names/titles, descriptions, and taking-requests openings), `skillIds`, `university` (matches owner or any member, including owning team's Owner/Admins on team projects), `hasOpenings`, `technologyIds`, `categoryId`, and an optional `sort` parameter (`Newest` / `Relevant`; defaults to `Relevant` when `search` is set, otherwise `Newest`).
3. Recommendations: new `DiscoveryController` with endpoints for recommended projects (`GET /api/v1/discovery/projects`) and recommended openings (`GET /api/v1/discovery/openings`, covering projects and teams). Score uses matching approved user skills against taking-requests `OpeningSkills` (count + coverage ratio) plus bonuses for same university and same faculty. Excludes private hosts, Archived/Completed projects, hosts the caller is already a member of, and openings/projects with a pending join request or pending project invitation. Returns an empty list if the user has no matching approved skills.
4. Suggested members: `GET /api/v1/openings/{openingId}/suggested-members`, `GET /api/v1/projects/{projectId}/suggested-members`, and `GET /api/v1/teams/{teamId}/suggested-members`. Managers only (private outsiders get 404, non-managers get 403). Uses skills from taking-requests openings only. Excludes existing members (including owning team's Owner/Admins), users with a pending join request or pending invitation on the host, blocked/unconfirmed users, and `NotLookingForProjects`. Gives `Available` priority over `Busy`. Optional `sameUniversity`, `sameFaculty`, `university`, `faculty`, and `availability` filters, plus university/faculty score bonuses. Never exposes email or phone.
5. Availability in user search (`GET /api/v1/users`): excludes `NotLookingForProjects` by default unless `availability` is explicitly requested.
6. Auth: public discovery (`GET /projects`, `GET /teams`, `GET /openings`, `GET /openings/{id}`, `GET /projects/{id}/openings`, `GET /teams/{id}/openings`) is `[AllowAnonymous]` (private hosts stay hidden / 404); personalized recommendations, suggested members, and `GET /users` stay `[Authorize]`.
7. Ordering and pagination: recommendations and suggested members sort by score descending then newest, using standard `PagedResponse<T>` (`Page`, `PageSize` default 20, max 100).

## Decisions for Openings and Join Requests (Phase 2.1, answered 2026-12-02)

1. An opening belongs to a project or a team (exactly one).
2. The people who manage the host create, edit, close and reopen openings: project Owner/Lead (with the owning team's Owner/Admins, through `Project.ActorFor`) or team Owner/Admin (`Team.CanManage`).
3. Required skills come from the catalog only: approved and active, 1 to 10. Skills already on an opening stay if an admin deactivates them later.
4. Seats: 1 to 10. Status `Open`/`Filled`/`Closed`. The opening becomes `Filled` by itself when accepted requests reach the seat count, and goes back to `Open` if a manager raises the seats. `Closed` is manual.
5. Optional `closesAt` date. After it nobody can apply and the opening drops out of lists. Checked when queried, no background job.
6. Openings of a private project/team are for members only: outsiders get 404 and can't apply. Public host → outsiders see and apply; managing routes → 403.
7. Join request message is optional (up to 1000 chars). A manager can add an optional rejection reason (up to 500 chars).
8. One pending request per user per opening (a user can apply to several openings of the same host). The applicant can withdraw it. After rejection or withdrawal they can apply again.
9. Accepting adds the user as `Member` (project or team). Owners change roles later the usual way.
10. Limits (30 members per project, 50 per team, 5 teams per user) are checked when applying and when accepting (409). When an opening becomes Filled or Closed, or its project/team is deleted, its pending requests are rejected and the applicants are notified.
11. Notifications: new request → the host's managers (`JoinRequestReceived`); accepted → the applicant (`JoinRequestAccepted`; the other managers get the usual `*MemberJoined`); rejected (by hand or automatically) → the applicant (`JoinRequestRejected`). Withdrawal notifies nobody.
12. Join event: `ProjectMemberJoined`/`TeamMemberJoined` keep one event with a required `AddedById` (the inviter or the manager who accepted) plus `InvitationId?` and `JoinRequestId?` (exactly one is set). Messaging and Meetings sync don't change; Notifications pick the text from the source.

Smaller choices made while building (not asked): at most 20 Open/Filled openings per project or team; `JoinRequestReceived` can be turned off (managers still see pending requests in the list); pending requests can be answered after `closesAt`; a closed opening is reopened with `POST reopen`; browsing needs a signed-in user; the requests list defaults to Pending.

## Decisions for Meetings (answered 2026-12-02)

1. A meeting belongs to a project or a team (exactly one).
2. Project Owner/Lead (including the owning team's Owner/Admins) or team Owner/Admin create meetings. The organizer or any manager edits and cancels.
3. The organizer picks attendees from the project/team members (default: everyone). Each attendee answers `Accepted`, `Declined` or `Tentative` (starts `Pending`). Only attendees are notified. All members can see the meetings.
4. No recurrence for now.
5. Time: `StartsAt` in UTC (`DateTimeOffset` in the API) plus `DurationMinutes`. The client converts to local time. No stored timezone.
6. One reminder per meeting, N minutes before it starts (default 15, in config), sent by a background job to attendees who didn't decline.
7. Cancel keeps the meeting with status `Cancelled` (read-only) and notifies attendees. No hard delete.
8. Deleting a project/team cancels its upcoming meetings without extra notifications. Leaving or being removed takes the user out of upcoming meetings' attendees.

Smaller choices made while building (not asked): the meeting is `Online` (link) or `InPerson` (location); changing the time resets RSVPs to `Pending`; attendees added in an edit get `MeetingScheduled`, the others `MeetingUpdated`.

## Decisions for Notifications (answered 2026-12-02)

1. New messages: one notification per conversation (not per message). It stays unread and is updated (last message, count) while new messages come in; the sender gets none.
2. `TeamMemberJoined` / `ProjectMemberJoined` notify managers only: team Owner/Admins; project Owner/Leads plus the owning team's Owner/Admins. Not the new member.
3. Extra events: invitation accepted/declined (to the inviter), removed from a team/project (to the removed user, not when they leave themselves), role changed (team, project, team ownership transfer), team/project deleted (to all members).
4. In-app only for now (no email). Preferences are on/off per type.
5. Realtime on a separate hub, `/hubs/notifications`, pushed with `Clients.User`.
6. Retention: read notifications are deleted 30 days after being read; any notification 90 days after being created. Numbers in config.
7. Users delete one notification, all read ones, or all (`?all=true`). Hard delete.
8. Every type is on by default and can be turned off, except team/project invitations.

## Decisions for Messaging (answered 2026-12-02)

1. DMs: any confirmed, non-blocked user can start a DM with any other user. Blocking between users comes in Phase 3 (Moderation).
2. Project conversation participants: the project's members plus the owning team's Owner and Admins (they act as project Owners). Team role changes update it.
3. Channels: the project's main conversation is `#general`. Owner/Lead create extra channels, rename and archive them. Channels are public (every project participant, kept in sync) or private (members chosen by Owner/Lead from the project's participants).
4. Private channels: Owner/Lead add and remove members. Nobody gets in automatically, including the owning team's Owner/Admins; the creator joins it.
5. Leaving: someone who leaves or is removed from a team, project or private channel stays a participant in read-only mode. They can read messages up to the time they left, and can't post.
6. Deleting a team or project archives its conversations: read-only for the participants at that time.
7. New participants see the whole history.
8. Edit and delete: only the author, within 15 minutes of sending. Deleted messages stay as "deleted" placeholders.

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

## Phase 1 module order (done)

1. ~~Identity & Auth~~
2. ~~Catalog (Admin): Tracks, Skills, Technologies, Categories~~
3. ~~Users/Profile: profile, photos (Cloudinary), skills, education, certificates, social links, track, public profile without email/phone, admin block/unblock~~
4. ~~Teams (new): Team, TeamMember, team invitations~~
5. ~~Projects: CRUD, visibility, status, members, invitations; owner is a User or a Team; move to team; team-delete rule~~
6. ~~Messaging: DMs, team/project conversations, channels, `LastReadAt`; SignalR hub with a `sub`-based `IUserIdProvider`~~
7. ~~Notifications: in-app + SignalR (`/hubs/notifications`) + preferences + cleanup job~~
8. ~~Meetings: project/team meetings, attendees + RSVP, reminders, notifications~~

~~Cleanup: legacy projects deleted, Dockerfile in `src/Freeqy.Api`, solution renamed to `Freeqy.sln`, CLAUDE.md and CI updated~~

## Phase 2 order

1. ~~2.1 Openings and Join Requests~~
2. ~~2.2 Discovery and Matching~~
3. ~~2.3 Tasks and Kanban~~
4. ~~2.4 Milestones, graduation projects, Supervisor~~
5. ~~2.5 Resources and Files~~
6. ~~2.6 Activity Log~~

**Phase 2 is done.**

## Phase 3 order

1. ~~3.1 Public Portfolio (portfolio page by username, projects, contributions from the activity log, technologies)~~
2. ~~3.2 Endorsements and Project Showcase~~
3. ~~3.3 Moderation and Trust (reports, blocking between users, admin dashboard, rate limits)~~
4. ~~3.4 Production readiness (HTTPS and security headers, monitoring, email templates, terms, account export and deletion)~~
5. ~~3.5 Deploy (CI/CD, staging, production)~~

One branch and PR per sub-phase. Ask the owner each sub-phase's open questions before writing code.

**Next:** Phase 4 (freelance), after the first real deploy and collecting feedback. Before that, the owner deploys: provide the VPS, domain and DNS, SMTP, Cloudinary and OAuth apps, create the GitHub environments (required reviewer on production) and secrets, run `deploy/scripts/setup-server.sh`, merge to `main` (staging deploys), approve production, then publish the terms and privacy documents as the seeded admin. Don't start Phase 4 until the owner asks.


## Conventions in the new code

- Handlers are `public sealed` (the Mediator generator in the Api project needs access). Validators are `internal sealed`.
- Handlers return `Result`/`Result<T>`. Errors are `Error` with `ErrorType`; `ApiController.Problem` maps them to HTTP. Field errors come as `ValidationError`.
- Data access goes through `IApplicationDbContext` (add a DbSet there for each new entity). No repositories.
- Entities inherit `Entity` (Guid v7 id, domain events). EF treats every `Entity` id as `ValueGeneratedNever`. Without that, a new child added through a navigation is saved as an UPDATE and fails.
- `IAuditable` / `ISoftDeletable` are filled by `AuditingInterceptor`. Domain events are published after SaveChanges.
- JWT claims: `sub` (user id), `preferred_username`, `role`. `MapInboundClaims = false`. Read the caller through `ICurrentUser`.
- Every new module needs integration tests (happy path, 401, 403, 404) in `tests/Freeqy.Api.IntegrationTests`, using `FreeqyApiFactory` (captures emails).
- Domain event handlers live next to their feature (`INotificationHandler<T>`, `public sealed`). They catch and log failures so a committed change never returns 500.
- Every new notification source is a handler in `NotificationEventsHandler` that calls `NotificationDispatcher`; add a `NotificationType` for it (and decide whether it can be turned off).
- Hub tests connect with `Microsoft.AspNetCore.SignalR.Client` over long polling through `factory.Server.CreateHandler()` (see `ChatHubTests`).
- Regenerate the migration:
  `rm -rf src/Freeqy.Infrastructure/Persistence/Migrations` then
  `ConnectionStrings__Database="Server=localhost;Database=Freeqy;Trusted_Connection=True;TrustServerCertificate=True" dotnet ef migrations add InitialCreate -p src/Freeqy.Infrastructure -s src/Freeqy.Api -o Persistence/Migrations`
  then re-add `migrationBuilder.AddFullTextSearch();` at the end of `Up` and `migrationBuilder.DropFullTextSearch();` at the start of `Down` (from `FullTextSearchMigrationExtensions`).
- The Bash tool's heredocs break on some content; write files with the Write tool.

## Things the owner should know

- The old SA password that used to be hard-coded in `compose.yaml` is still in git history. Rotate it if it was used anywhere real.
- `.claude/skills` is untracked on purpose (not committed).
- Running the new API locally needs `ConnectionStrings:Database`, `Jwt:Key` (32+ chars) and `App:FrontendUrl` (user-secrets). Without SMTP, emails are logged in Development only.
- Cloudinary keys go in user-secrets of `src/Freeqy.Api`: `Cloudinary:CloudName`, `Cloudinary:ApiKey`, `Cloudinary:ApiSecret`. Uploads go under `Cloudinary:RootFolder` (`freeqy` by default; set `freeqy-dev` locally so dev uploads stay apart).
- Integration tests seed an admin (`admin@freeqy.test`) through `Database:SeedAdmin`; use `TestAccounts.CreateUserAsync` / `CreateAdminClientAsync` in new tests.
