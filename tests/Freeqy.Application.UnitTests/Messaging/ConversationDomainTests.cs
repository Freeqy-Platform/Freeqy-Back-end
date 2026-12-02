using Freeqy.Domain.Messaging;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;

namespace Freeqy.Application.UnitTests.Messaging;

public class ConversationDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _c = Guid.NewGuid();

    private static ProjectDetails Details() => new("Smart Campus", null, ProjectVisibility.Public, Guid.NewGuid(), []);

    /// <summary>A project owned by <paramref name="owner"/> with <paramref name="others"/> as members, and the owner's actor.</summary>
    private static (Project Project, ProjectActor Owner) ProjectWith(Guid owner, ProjectRole role = ProjectRole.Member, params Guid[] others)
    {
        var project = Project.CreateForUser(Details(), owner, Now);
        var actor = project.ActorFor(owner, null);
        foreach (var other in others)
        {
            var invitation = project.Invite(actor, other, role, Now).Value;
            project.Accept(invitation.Id, other, Now).IsSuccess.ShouldBeTrue();
        }

        return (project, actor);
    }

    [Fact]
    public void Direct_key_is_the_same_whoever_starts()
    {
        Conversation.DirectKeyFor(_a, _b).ShouldBe(Conversation.DirectKeyFor(_b, _a));

        var dm = Conversation.StartDirect(_a, _b, Now).Value;
        dm.Type.ShouldBe(ConversationType.Direct);
        dm.Participants.Select(p => p.UserId).ShouldBe([_a, _b], ignoreOrder: true);
    }

    [Fact]
    public void Cannot_start_a_dm_with_yourself()
    {
        Conversation.StartDirect(_a, _a, Now).Error.ShouldBe(MessagingErrors.CannotMessageYourself);
    }

    [Fact]
    public void Posting_updates_last_message_and_the_senders_read_marker()
    {
        var dm = Conversation.StartDirect(_a, _b, Now).Value;
        var later = Now.AddMinutes(5);

        var message = dm.Post(_a, "  hello  ", later).Value;

        message.Content.ShouldBe("hello");
        message.DomainEvents.OfType<MessagePosted>().ShouldHaveSingleItem().Content.ShouldBe("hello");
        dm.LastMessageAt.ShouldBe(later);
        dm.ParticipantOf(_a)!.LastReadAt.ShouldBe(later);
        dm.ParticipantOf(_b)!.LastReadAt.ShouldBe(Now);
    }

    [Fact]
    public void Outsiders_cannot_post()
    {
        var dm = Conversation.StartDirect(_a, _b, Now).Value;

        dm.Post(_c, "hi", Now).Error.ShouldBe(MessagingErrors.NotFound);
        dm.CanRead(_c).ShouldBeFalse();
    }

    [Fact]
    public void Sync_adds_new_members_and_makes_removed_ones_read_only()
    {
        var team = Conversation.ForTeam(Guid.NewGuid(), [_a, _b], Now);
        team.ClearDomainEvents();

        team.SyncParticipants(new HashSet<Guid> { _a, _c }, Now.AddHours(1));

        team.IsActiveParticipant(_c).ShouldBeTrue();
        team.CanRead(_b).ShouldBeTrue();
        team.IsActiveParticipant(_b).ShouldBeFalse();
        team.ParticipantOf(_b)!.LeftAt.ShouldBe(Now.AddHours(1));
        team.Post(_b, "still here?", Now.AddHours(2)).Error.ShouldBe(MessagingErrors.ReadOnly);
        team.DomainEvents.OfType<ParticipantAdded>().ShouldHaveSingleItem().UserId.ShouldBe(_c);
        team.DomainEvents.OfType<ParticipantRemoved>().ShouldHaveSingleItem().UserId.ShouldBe(_b);
    }

    [Fact]
    public void Sync_brings_back_a_returning_member_and_is_idempotent()
    {
        var team = Conversation.ForTeam(Guid.NewGuid(), [_a, _b], Now);
        team.SyncParticipants(new HashSet<Guid> { _a }, Now.AddHours(1));
        team.SyncParticipants(new HashSet<Guid> { _a, _b }, Now.AddHours(2));
        team.ClearDomainEvents();

        team.SyncParticipants(new HashSet<Guid> { _a, _b }, Now.AddHours(3));

        team.IsActiveParticipant(_b).ShouldBeTrue();
        team.Participants.Count.ShouldBe(2);
        team.DomainEvents.ShouldBeEmpty();
    }

    [Fact]
    public void Read_marker_of_someone_who_left_stops_at_the_time_they_left()
    {
        var team = Conversation.ForTeam(Guid.NewGuid(), [_a, _b], Now);
        team.SyncParticipants(new HashSet<Guid> { _a }, Now.AddHours(1));

        team.MarkRead(_b, Now.AddHours(5)).IsSuccess.ShouldBeTrue();

        team.ParticipantOf(_b)!.LastReadAt.ShouldBe(Now.AddHours(1));
    }

    [Fact]
    public void Archived_conversations_are_read_only()
    {
        var team = Conversation.ForTeam(Guid.NewGuid(), [_a], Now);
        team.Archive(Now);

        team.Post(_a, "hi", Now).Error.ShouldBe(MessagingErrors.ReadOnly);
        team.CanRead(_a).ShouldBeTrue();
    }

    [Fact]
    public void Only_owner_or_lead_create_channels()
    {
        var (project, owner) = ProjectWith(_a, ProjectRole.Member, _b);
        var member = project.ActorFor(_b, null);

        Conversation.CreateChannel(member, project.Id, "design", null, false, new HashSet<Guid> { _a, _b }, [], Now)
            .Error.ShouldBe(MessagingErrors.ChannelNotAllowed);

        var channel = Conversation.CreateChannel(owner, project.Id, "  #UI  design ", null, false, new HashSet<Guid> { _a, _b }, [], Now).Value;
        channel.Name.ShouldBe("UI-design");
        channel.NormalizedName.ShouldBe("UI-DESIGN");
        channel.Participants.Select(p => p.UserId).ShouldBe([_a, _b], ignoreOrder: true);
    }

    [Fact]
    public void Private_channels_start_with_creator_and_chosen_members_only()
    {
        var (project, owner) = ProjectWith(_a, ProjectRole.Member, _b, _c);
        var participants = new HashSet<Guid> { _a, _b, _c };

        var channel = Conversation.CreateChannel(owner, project.Id, "secret", null, true, participants, [_b], Now).Value;

        channel.Participants.Select(p => p.UserId).ShouldBe([_a, _b], ignoreOrder: true);
        Conversation.CreateChannel(owner, project.Id, "x", null, true, participants, [Guid.NewGuid()], Now)
            .Error.ShouldBe(MessagingErrors.NotProjectParticipant);
    }

    [Fact]
    public void Syncing_a_private_channel_only_removes_people()
    {
        var (project, owner) = ProjectWith(_a, ProjectRole.Member, _b, _c);
        var channel = Conversation.CreateChannel(owner, project.Id, "secret", null, true, new HashSet<Guid> { _a, _b, _c }, [_b], Now).Value;

        channel.SyncParticipants(new HashSet<Guid> { _a, _c }, Now.AddHours(1));

        channel.IsActiveParticipant(_c).ShouldBeFalse();
        channel.CanRead(_c).ShouldBeFalse();
        channel.IsActiveParticipant(_b).ShouldBeFalse();
        channel.CanRead(_b).ShouldBeTrue();
    }

    [Fact]
    public void Private_channel_members_are_managed_by_owner_or_lead()
    {
        var (project, owner) = ProjectWith(_a, ProjectRole.Member, _b, _c);
        var member = project.ActorFor(_b, null);
        var channel = Conversation.CreateChannel(owner, project.Id, "secret", null, true, new HashSet<Guid> { _a, _b, _c }, [_b], Now).Value;

        channel.AddChannelMember(member, _c, true, Now).Error.ShouldBe(MessagingErrors.ChannelNotAllowed);
        channel.AddChannelMember(owner, _c, false, Now).Error.ShouldBe(MessagingErrors.NotProjectParticipant);
        channel.AddChannelMember(owner, _c, true, Now).IsSuccess.ShouldBeTrue();
        channel.AddChannelMember(owner, _c, true, Now).Error.ShouldBe(MessagingErrors.AlreadyInChannel);

        channel.RemoveChannelMember(member, _c, Now).Error.ShouldBe(MessagingErrors.ChannelNotAllowed);
        channel.RemoveChannelMember(member, _b, Now).IsSuccess.ShouldBeTrue(); // leaving
        channel.IsActiveParticipant(_b).ShouldBeFalse();
    }

    [Fact]
    public void Public_channel_members_cannot_be_hand_picked()
    {
        var (project, owner) = ProjectWith(_a, ProjectRole.Member, _b);
        var channel = Conversation.CreateChannel(owner, project.Id, "random", null, false, new HashSet<Guid> { _a, _b }, [], Now).Value;

        channel.AddChannelMember(owner, _b, true, Now).Error.ShouldBe(MessagingErrors.NotPrivateChannel);
        channel.RemoveChannelMember(owner, _b, Now).Error.ShouldBe(MessagingErrors.NotPrivateChannel);
    }

    [Fact]
    public void General_cannot_be_managed_like_a_channel()
    {
        var (project, owner) = ProjectWith(_a);
        var general = Conversation.ForProject(project.Id, [_a], Now);

        general.UpdateChannel(owner, "renamed", null).Error.ShouldBe(MessagingErrors.NotAChannel);
        general.ArchiveChannel(owner, Now).Error.ShouldBe(MessagingErrors.NotAChannel);
    }

    [Fact]
    public void Author_edits_and_deletes_within_fifteen_minutes()
    {
        var dm = Conversation.StartDirect(_a, _b, Now).Value;
        var message = dm.Post(_a, "helo", Now).Value;

        message.Edit(_b, "hijack", Now).Error.ShouldBe(MessagingErrors.NotYourMessage);
        message.Edit(_a, "hello", Now.AddMinutes(10)).IsSuccess.ShouldBeTrue();
        message.Content.ShouldBe("hello");
        message.EditedAt.ShouldBe(Now.AddMinutes(10));

        message.Delete(_a, Now.AddMinutes(16)).Error.ShouldBe(MessagingErrors.EditWindowClosed);
        message.Delete(_a, Now.AddMinutes(14)).IsSuccess.ShouldBeTrue();
        message.Content.ShouldBeNull();
        message.IsDeleted.ShouldBeTrue();
        message.Edit(_a, "back", Now.AddMinutes(14)).Error.ShouldBe(MessagingErrors.MessageDeleted);
    }

    [Fact]
    public void Team_and_project_membership_changes_raise_events()
    {
        var team = Team.Create("Crafters", null, TeamVisibility.Public, _a, Now);
        team.DomainEvents.OfType<TeamCreated>().ShouldHaveSingleItem();
        var invitation = team.Invite(_a, _b, TeamRole.Member, Now).Value;
        team.Accept(invitation.Id, _b, Now);
        team.ChangeRole(_a, _b, TeamRole.Admin);
        team.RemoveMember(_a, _b);
        team.Delete(_a);

        team.DomainEvents.OfType<TeamMemberRoleChanged>().ShouldHaveSingleItem().Role.ShouldBe(TeamRole.Admin);
        team.DomainEvents.OfType<TeamMemberLeft>().ShouldHaveSingleItem().UserId.ShouldBe(_b);
        team.DomainEvents.OfType<TeamDeleted>().ShouldHaveSingleItem();

        var (project, owner) = ProjectWith(_a, ProjectRole.Member, _b);
        project.Leave(_b);
        project.Delete(owner);

        project.DomainEvents.OfType<ProjectCreated>().ShouldHaveSingleItem();
        project.DomainEvents.OfType<ProjectMemberLeft>().ShouldHaveSingleItem().UserId.ShouldBe(_b);
        project.DomainEvents.OfType<ProjectDeleted>().ShouldHaveSingleItem();
    }
}
