# Handoff: Phase 2 in progress

> Last updated 2026-12-02 (Phase 2.1 Openings and Join Requests). Read this first in a new session, then `docs/ROADMAP.md` and `docs/adr/0001-clean-architecture.md`.

## Where things stand

- Branch: `refactor/clean-architecture`. Merged to `main` through PR #33 (foundation + Identity), PR #34 (Catalog + Users), PR #35 (Teams), PR #36 (Projects), PR #37 (Messaging), PR #38 (Notifications) PR #39 (Meetings) and PR #40 (Phase 1 cleanup). Phase 2.1 (Openings and Join Requests) is in its own PR. Keep working on the same branch and open a new PR per change.
- **Phase 0 (hardening the legacy API): done.** Commits `433f6d9` and `aa8e261`.
- **Phase 1 (Clean Architecture): done.** Every module is ported and merged (Meetings, the last one, in PR #39). The cleanup removed the legacy project.
  - New solution under `src/` (Domain, Application, Infrastructure, Api) and `tests/` (Architecture, Application.UnitTests, Api.IntegrationTests), on .NET 10.
  - The legacy `Freeqy-APIs/` and `Freeqy-APIs.Tests/` projects (net9) are deleted. The solution is now `Freeqy.sln` (only `src/` and `tests/`). The Dockerfile is `src/Freeqy.Api/Dockerfile` (build context: repo root); `compose.yaml` stays at the root so it keeps reading `.env`, and now runs the new API. CI uses only the .NET 10 SDK and also builds the Docker image.
- **Phase 2.1 (Openings and Join Requests): built**, see below. Next is 2.2 (Discovery and Matching).
- All tests pass: 5 architecture, 124 unit, 99 integration (Testcontainers SQL Server, needs Docker running).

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
- Sources: `NotificationEventsHandler` handles `TeamInvitationCreated`, `TeamInvitationDeclined`, `TeamMemberJoined`, `TeamMemberLeft` (removals only), `TeamMemberRoleChanged`, `TeamDeleted`, the same six for projects (`ProjectInvitationCreated`, `ProjectInvitationDeclined`, `ProjectMemberJoined`, `ProjectMemberLeft`, `ProjectMemberRoleChanged`, `ProjectDeleted`), `ProjectMovedToTeam`, `MessagePosted` and `ConversationRead` (reading a conversation reads its message notification), plus `JoinRequestCreated` and `JoinRequestRejected` since 2.1 (see Openings). Failures are logged, not thrown.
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
- Not built: project images/showcase (Phase 3), Supervisor (2.4), legacy timeline/history endpoints (dropped with `UserProjectHistory`).

### Teams (what was built)

- Domain: `Team` (aggregate, soft-deletable) with `TeamMember` and `TeamInvitation`. All rules live on `Team`: `Invite`, `Accept`, `Decline`, `CancelInvitation`, `ChangeRole`, `TransferOwnership`, `RemoveMember`, `Leave`, `Delete`, plus `CanManage(userId)` and `IsVisibleTo(userId)` for the Projects module to reuse.
- Limits: 50 members per team; a user is in at most 5 teams and owns at most 3 (checked in handlers through `TeamQueries.MembershipCountAsync` / `OwnedCountAsync`, counting live teams only). Invitations expire after 14 days. Team names are unique among live teams.
- Roles: Owner does everything; Admin edits the team, invites Members, removes Members and cancels invitations; only the Owner invites or promotes Admins, transfers ownership (old owner becomes Admin) and deletes. The Owner can't leave.
- Private teams return 404 (never 403) to non-members (`TeamResults.HideFrom`).
- `TeamsController` at `/api/v1/teams`: `GET` (public list, `?mine=true` for mine), `GET {id}`, `POST`, `PUT {id}`, `DELETE {id}`, `PUT {id}/members/{userId}/role`, `DELETE {id}/members/{userId}`, `POST {id}/leave`, `POST {id}/transfer-ownership`, `GET/POST {id}/invitations`, `DELETE {id}/invitations/{invitationId}`, `GET invitations/mine`, `POST invitations/{id}/accept|decline`.
- Domain events `TeamInvitationCreated` and `TeamMemberJoined` feed the Notifications module.
- Deleting a team soft-deletes it and hard-deletes its members and invitations. It is refused (409 `Team.HasProjects`) while the team owns live projects.
- Not built: team avatar/banner (can reuse `IFileStorage`). Join requests are in the Openings module (2.1).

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
2. 2.2 Discovery and Matching
3. 2.3 Tasks and Kanban
4. 2.4 Milestones, graduation projects, Supervisor
5. 2.5 Resources and Files
6. 2.6 Activity Log

**Next:** 2.2 Discovery and Matching. Ask the owner the open questions for it first.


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
- The Bash tool's heredocs break on some content; write files with the Write tool.

## Things the owner should know

- The old SA password that used to be hard-coded in `compose.yaml` is still in git history. Rotate it if it was used anywhere real.
- `.claude/skills` is untracked on purpose (not committed).
- Running the new API locally needs `ConnectionStrings:Database`, `Jwt:Key` (32+ chars) and `App:FrontendUrl` (user-secrets). Without SMTP, emails are logged in Development only.
- Cloudinary keys go in user-secrets of `src/Freeqy.Api`: `Cloudinary:CloudName`, `Cloudinary:ApiKey`, `Cloudinary:ApiSecret`. Uploads go under `Cloudinary:RootFolder` (`freeqy` by default; set `freeqy-dev` locally so dev uploads stay apart).
- Integration tests seed an admin (`admin@freeqy.test`) through `Database:SeedAdmin`; use `TestAccounts.CreateUserAsync` / `CreateAdminClientAsync` in new tests.
