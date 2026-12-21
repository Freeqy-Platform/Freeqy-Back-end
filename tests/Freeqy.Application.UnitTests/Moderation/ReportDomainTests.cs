using Freeqy.Domain.Moderation;

namespace Freeqy.Application.UnitTests.Moderation;

public class ReportDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _reporter = Guid.NewGuid();
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _admin = Guid.NewGuid();
    private readonly Guid _target = Guid.NewGuid();

    private Report NewReport(
        ReportTargetType type = ReportTargetType.Message, ReportReason reason = ReportReason.Spam, string? details = null, Guid? owner = null) =>
        Report.Create(_reporter, type, _target, owner ?? _owner, reason, details, "snapshot", Now).Value;

    // ---------- Create ----------

    [Fact]
    public void Create_opens_the_report_with_trimmed_text()
    {
        var report = Report.Create(_reporter, ReportTargetType.Project, _target, _owner, ReportReason.Scam, "  fake  ", "  Smart Campus ", Now).Value;

        report.ReporterId.ShouldBe(_reporter);
        report.TargetType.ShouldBe(ReportTargetType.Project);
        report.TargetId.ShouldBe(_target);
        report.TargetOwnerId.ShouldBe(_owner);
        report.Reason.ShouldBe(ReportReason.Scam);
        report.Details.ShouldBe("fake");
        report.Snapshot.ShouldBe("Smart Campus");
        report.Status.ShouldBe(ReportStatus.Open);
        report.CreatedAt.ShouldBe(Now);
        report.IsOpen.ShouldBeTrue();
        (report.ReviewerId, report.Action, report.ClosedById, report.ClosedAt).ShouldBe((null, null, null, null));
        report.DomainEvents.ShouldBeEmpty();
    }

    [Fact]
    public void Blank_details_and_snapshot_become_null()
    {
        var report = Report.Create(_reporter, ReportTargetType.User, _target, _owner, ReportReason.Spam, "   ", " ", Now).Value;
        (report.Details, report.Snapshot).ShouldBe((null, null));
    }

    [Fact]
    public void Long_details_and_snapshot_are_truncated_with_an_ellipsis()
    {
        var report = Report.Create(_reporter, ReportTargetType.Message, _target, _owner, ReportReason.Other,
            new string('d', Report.DetailsMaxLength + 50), new string('s', Report.SnapshotMaxLength + 50), Now).Value;

        report.Details!.Length.ShouldBe(Report.DetailsMaxLength);
        report.Details.ShouldEndWith("…");
        report.Snapshot!.Length.ShouldBe(Report.SnapshotMaxLength);
        report.Snapshot.ShouldEndWith("…");
    }

    [Fact]
    public void Text_at_the_max_length_is_kept_whole()
    {
        var details = new string('d', Report.DetailsMaxLength);
        Report.Create(_reporter, ReportTargetType.Message, _target, _owner, ReportReason.Spam, details, null, Now).Value
            .Details.ShouldBe(details);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void Other_needs_details(string? details) =>
        Report.Create(_reporter, ReportTargetType.Message, _target, _owner, ReportReason.Other, details, null, Now)
            .Error.ShouldBe(ReportErrors.DetailsRequired);

    [Fact]
    public void Other_with_details_is_accepted() =>
        Report.Create(_reporter, ReportTargetType.Message, _target, _owner, ReportReason.Other, "weird", null, Now)
            .IsSuccess.ShouldBeTrue();

    [Fact]
    public void Reporting_yourself_or_your_own_content_is_refused()
    {
        Report.Create(_reporter, ReportTargetType.User, _reporter, _reporter, ReportReason.Spam, null, null, Now)
            .Error.ShouldBe(ReportErrors.CannotReportSelf);
        Report.Create(_reporter, ReportTargetType.Endorsement, _target, _reporter, ReportReason.Spam, null, null, Now)
            .Error.ShouldBe(ReportErrors.CannotReportSelf);
    }

    [Fact]
    public void A_target_without_an_owner_is_allowed()
    {
        var report = Report.Create(_reporter, ReportTargetType.Project, _target, null, ReportReason.Spam, null, null, Now).Value;
        report.TargetOwnerId.ShouldBeNull();
    }

    // ---------- Review ----------

    [Fact]
    public void Start_review_moves_it_to_in_review_and_again_to_a_new_reviewer()
    {
        var report = NewReport();

        report.StartReview(_admin, Now.AddMinutes(1)).IsSuccess.ShouldBeTrue();
        (report.Status, report.ReviewerId, report.ReviewStartedAt).ShouldBe((ReportStatus.InReview, (Guid?)_admin, (DateTime?)Now.AddMinutes(1)));
        report.IsOpen.ShouldBeTrue();

        var other = Guid.NewGuid();
        report.StartReview(other, Now.AddMinutes(2)).IsSuccess.ShouldBeTrue();
        (report.Status, report.ReviewerId, report.ReviewStartedAt).ShouldBe((ReportStatus.InReview, (Guid?)other, (DateTime?)Now.AddMinutes(2)));
    }

    [Fact]
    public void A_closed_report_cannot_be_reviewed()
    {
        var resolved = NewReport();
        resolved.Resolve(_admin, ReportAction.None, null, Now).IsSuccess.ShouldBeTrue();
        resolved.StartReview(_admin, Now).Error.ShouldBe(ReportErrors.AlreadyClosed);

        var dismissed = NewReport();
        dismissed.Dismiss(_admin, null, Now).IsSuccess.ShouldBeTrue();
        dismissed.StartReview(_admin, Now).Error.ShouldBe(ReportErrors.AlreadyClosed);
        dismissed.Status.ShouldBe(ReportStatus.Dismissed);
    }

    // ---------- Resolve ----------

    [Theory]
    [InlineData(ReportAction.None)]
    [InlineData(ReportAction.BlockUser)]
    public void Resolve_closes_with_the_action_and_raises_report_closed(ReportAction action)
    {
        var report = NewReport();
        report.StartReview(_admin, Now);
        var later = Now.AddHours(1);

        report.Resolve(_admin, action, "  handled  ", later).IsSuccess.ShouldBeTrue();

        report.Status.ShouldBe(ReportStatus.Resolved);
        report.IsOpen.ShouldBeFalse();
        report.Action.ShouldBe(action);
        report.AdminNote.ShouldBe("handled");
        (report.ClosedById, report.ClosedAt).ShouldBe(((Guid?)_admin, (DateTime?)later));

        var closed = report.DomainEvents.OfType<ReportClosed>().ShouldHaveSingleItem();
        closed.ShouldBe(new ReportClosed(report.Id, _reporter, ReportTargetType.Message, _target, ReportStatus.Resolved, action, _admin));
        report.DomainEvents.OfType<ReportedContentRemoved>().ShouldBeEmpty();
    }

    [Fact]
    public void Long_admin_notes_are_truncated_and_blank_ones_cleared()
    {
        var report = NewReport();
        report.Resolve(_admin, ReportAction.None, new string('n', Report.NoteMaxLength + 10), Now);
        report.AdminNote!.Length.ShouldBe(Report.NoteMaxLength);
        report.AdminNote.ShouldEndWith("…");

        var blank = NewReport();
        blank.Resolve(_admin, ReportAction.None, "  ", Now);
        blank.AdminNote.ShouldBeNull();
    }

    [Fact]
    public void Removing_content_on_the_primary_report_tells_the_owner_with_the_reports_reason()
    {
        var report = NewReport(ReportTargetType.Endorsement, ReportReason.Harassment);

        report.Resolve(_admin, ReportAction.RemoveContent, null, Now).IsSuccess.ShouldBeTrue();

        report.DomainEvents.OfType<ReportClosed>().ShouldHaveSingleItem();
        report.DomainEvents.OfType<ReportedContentRemoved>().ShouldHaveSingleItem()
            .ShouldBe(new ReportedContentRemoved(report.Id, ReportTargetType.Endorsement, _target, _owner, ReportReason.Harassment, _admin));
    }

    [Fact]
    public void Removing_content_on_a_secondary_report_does_not_tell_the_owner_again()
    {
        var report = NewReport();

        report.Resolve(_admin, ReportAction.RemoveContent, null, Now, primary: false).IsSuccess.ShouldBeTrue();

        report.Action.ShouldBe(ReportAction.RemoveContent);
        report.DomainEvents.OfType<ReportClosed>().ShouldHaveSingleItem();
        report.DomainEvents.OfType<ReportedContentRemoved>().ShouldBeEmpty();
    }

    [Fact]
    public void Removing_content_without_an_owner_raises_no_removal_event()
    {
        var report = Report.Create(_reporter, ReportTargetType.Project, _target, null, ReportReason.Spam, null, null, Now).Value;

        report.Resolve(_admin, ReportAction.RemoveContent, null, Now).IsSuccess.ShouldBeTrue();

        report.DomainEvents.OfType<ReportedContentRemoved>().ShouldBeEmpty();
    }

    [Fact]
    public void A_user_target_has_no_content_to_remove()
    {
        var report = NewReport(ReportTargetType.User);

        report.Resolve(_admin, ReportAction.RemoveContent, null, Now).Error.ShouldBe(ReportErrors.ActionNotSupported);

        report.Status.ShouldBe(ReportStatus.Open);
        report.IsOpen.ShouldBeTrue();
        report.Action.ShouldBeNull();
        report.DomainEvents.ShouldBeEmpty();

        report.Resolve(_admin, ReportAction.BlockUser, null, Now).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void A_closed_report_cannot_be_resolved_or_dismissed_again()
    {
        var report = NewReport();
        report.Resolve(_admin, ReportAction.None, null, Now).IsSuccess.ShouldBeTrue();

        report.Resolve(_admin, ReportAction.RemoveContent, null, Now).Error.ShouldBe(ReportErrors.AlreadyClosed);
        report.Dismiss(_admin, null, Now).Error.ShouldBe(ReportErrors.AlreadyClosed);
        report.Status.ShouldBe(ReportStatus.Resolved);
        report.Action.ShouldBe(ReportAction.None);
        report.DomainEvents.OfType<ReportClosed>().ShouldHaveSingleItem();
    }

    // ---------- Dismiss ----------

    [Fact]
    public void Dismiss_closes_without_an_action()
    {
        var report = NewReport();
        report.StartReview(_admin, Now);

        report.Dismiss(_admin, " not a problem ", Now.AddHours(1)).IsSuccess.ShouldBeTrue();

        report.Status.ShouldBe(ReportStatus.Dismissed);
        report.IsOpen.ShouldBeFalse();
        report.Action.ShouldBeNull();
        report.AdminNote.ShouldBe("not a problem");
        (report.ClosedById, report.ClosedAt).ShouldBe(((Guid?)_admin, (DateTime?)Now.AddHours(1)));
        report.DomainEvents.OfType<ReportClosed>().ShouldHaveSingleItem()
            .ShouldBe(new ReportClosed(report.Id, _reporter, ReportTargetType.Message, _target, ReportStatus.Dismissed, null, _admin));
        report.DomainEvents.OfType<ReportedContentRemoved>().ShouldBeEmpty();

        report.Dismiss(_admin, null, Now).Error.ShouldBe(ReportErrors.AlreadyClosed);
    }
}
