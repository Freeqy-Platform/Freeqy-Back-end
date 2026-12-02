# ADR 0001: Clean Architecture with CQRS

- Status: Accepted (2026-12-02)
- Context: the original `Freeqy-APIs` project put all logic in large services (UserService was 1800+ lines), with authorization checks repeated in each one. Before going public, the backend is rebuilt under `src/` with clear layers. There is no production data, so the schema starts fresh.

## Decisions

| Topic | Decision | Why |
|---|---|---|
| Layers | `Domain` ← `Application` ← `Infrastructure` ← `Api`, enforced by `tests/Freeqy.ArchitectureTests` | Keeps business rules independent of EF Core, ASP.NET and providers |
| Target framework | .NET 10 (LTS) | .NET 9 support ended Nov 2026 |
| Use cases | CQRS with `Mediator` (martinothamar, MIT, source-generated). One file per use case: command/query, validator, handler | MediatR is commercial now; source generation avoids reflection |
| Results | Handlers return `Result`/`Result<T>` with a typed `Error` (`ErrorType` → HTTP status in `ApiController`). No exceptions for expected failures | Explicit failure paths; HTTP stays in the Api layer |
| Validation | FluentValidation validators run by `ValidationBehavior`; all field errors returned together | One place for input rules |
| Data access | Handlers use `IApplicationDbContext` (DbSets) directly. No generic repositories | Less ceremony for a solo developer; EF Core is already a unit of work |
| Identity | `User : IdentityUser<Guid>` lives in Domain (references only `Microsoft.Extensions.Identity.Stores`, no EF). Handlers use `UserManager<User>` | Users are central to the domain; keeping a separate user entity would duplicate Identity |
| IDs | `Guid` v7 created in code for every entity; EF configured with `ValueGeneratedNever` | Ordered GUIDs index well; no database round-trip for ids |
| Domain events | Entities raise `IDomainEvent`; published after `SaveChanges` succeeds (`DomainEventsInterceptor`) | Side effects (notifications, emails, realtime) never fire for rolled-back changes |
| Auditing / soft delete | `IAuditable` and `ISoftDeletable` handled by `AuditingInterceptor` | No hand-written timestamps |

## Authentication changes from the old API

- Refresh tokens are stored as SHA-256 hashes, rotated on every use, and reusing a rotated token revokes all of the user's sessions.
- `POST /auth/refresh` only needs the refresh token (no expired access token).
- Roles are in the JWT (`role` claim), so `[Authorize(Roles = ...)]` actually works. The old tokens had no role claims.
- Lockout after 5 failed passwords (15 min). Blocked users can't sign in or refresh.
- Confirmation and reset codes are no longer written to logs. Without SMTP, emails are logged only in Development.
- OAuth callback redirects with a one-time code; the frontend swaps it via `POST /auth/external/exchange`, so tokens never appear in URLs.
- Forgot password and resend confirmation always return 204, so they can't be used to discover registered emails.

## Migration plan

Modules are ported one at a time into `src/` (see `docs/ROADMAP.md`, Phase 1). The old `Freeqy-APIs` project kept building until every module was ported and was deleted at the end of Phase 1 (2026-12-02). Until release, the EF migration is regenerated as a single `InitialCreate`.
