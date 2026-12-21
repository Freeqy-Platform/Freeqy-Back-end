using Freeqy.Domain.Users;

namespace Freeqy.Application.UnitTests.Users;

public class UserDeletionTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);

    private static User NewUser() => User.Create("mona@freeqy.test", "mona", "Mona", "Ali", emailConfirmed: true);

    [Fact]
    public void Grace_period_is_fourteen_days()
    {
        User.DeletionGracePeriod.ShouldBe(TimeSpan.FromDays(14));
    }

    [Fact]
    public void A_new_user_has_no_pending_deletion()
    {
        var user = NewUser();

        user.IsDeletionPending.ShouldBeFalse();
        user.IsDeleted.ShouldBeFalse();
        user.DeletionRequestedAt.ShouldBeNull();
        user.DeletionScheduledFor.ShouldBeNull();
        user.AccountDeletedAt.ShouldBeNull();
    }

    [Fact]
    public void RequestDeletion_schedules_the_deletion_after_the_grace_period()
    {
        var user = NewUser();

        user.RequestDeletion(Now).IsSuccess.ShouldBeTrue();

        user.DeletionRequestedAt.ShouldBe(Now);
        user.DeletionScheduledFor.ShouldBe(Now.AddDays(14));
        user.IsDeletionPending.ShouldBeTrue();
        user.IsDeleted.ShouldBeFalse();
    }

    [Fact]
    public void Requesting_again_keeps_the_first_schedule()
    {
        var user = NewUser();
        user.RequestDeletion(Now);

        user.RequestDeletion(Now.AddDays(3)).IsSuccess.ShouldBeTrue();

        user.DeletionRequestedAt.ShouldBe(Now);
        user.DeletionScheduledFor.ShouldBe(Now.AddDays(14));
    }

    [Fact]
    public void CancelDeletion_clears_the_pending_request()
    {
        var user = NewUser();
        user.RequestDeletion(Now);

        user.CancelDeletion().IsSuccess.ShouldBeTrue();

        user.DeletionRequestedAt.ShouldBeNull();
        user.DeletionScheduledFor.ShouldBeNull();
        user.IsDeletionPending.ShouldBeFalse();
    }

    [Fact]
    public void A_cancelled_request_can_be_made_again_with_a_new_schedule()
    {
        var user = NewUser();
        user.RequestDeletion(Now);
        user.CancelDeletion();

        var later = Now.AddDays(5);
        user.RequestDeletion(later).IsSuccess.ShouldBeTrue();

        user.DeletionRequestedAt.ShouldBe(later);
        user.DeletionScheduledFor.ShouldBe(later.AddDays(14));
    }

    [Fact]
    public void CancelDeletion_without_a_pending_request_fails()
    {
        var user = NewUser();

        var result = user.CancelDeletion();

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(UserErrors.DeletionNotRequested);
    }

    [Fact]
    public void Anonymize_wipes_the_personal_data_on_the_row()
    {
        var user = NewUser();
        user.PhoneNumber = "+201000000000";
        user.PhoneNumberConfirmed = true;
        user.PasswordHash = "hash";
        user.TwoFactorEnabled = true;
        user.NormalizedEmail = "MONA@FREEQY.TEST";
        var securityStamp = user.SecurityStamp;
        user.UpdateProfile(new ProfileDetails("Mona", "Ali", "Backend dev", UserAvailability.Available, Guid.NewGuid(), true, "Cairo University", "Engineering", 2027));
        user.SetSkills([Guid.NewGuid(), Guid.NewGuid()]);
        user.ReplaceEducation([new EducationDetails("Cairo University", "BSc", "CS", null, null, null, null)]);
        user.ReplaceCertificates([new CertificateDetails("AZ-900", "Microsoft", null, null, null, null)]);
        user.ReplaceSocialLinks([(SocialPlatform.GitHub, "https://github.com/mona")]);
        user.SetImage(ProfileImageKind.Photo, "https://img/photo", "photo-key");
        user.SetImage(ProfileImageKind.Banner, "https://img/banner", "banner-key");
        user.AddRefreshToken("token-hash", Now.AddDays(7), Now);

        var keys = user.Anonymize(Now);

        keys.ShouldBe(["photo-key", "banner-key"], ignoreOrder: true);

        user.FirstName.ShouldBe("Deleted");
        user.LastName.ShouldBe("user");
        user.FullName.ShouldBe("Deleted user");
        user.Summary.ShouldBeNull();
        user.Availability.ShouldBe(UserAvailability.NotLookingForProjects);
        user.TrackId.ShouldBeNull();
        user.IsStudent.ShouldBeFalse();
        user.University.ShouldBeNull();
        user.Faculty.ShouldBeNull();
        user.GraduationYear.ShouldBeNull();
        user.IsPortfolioPrivate.ShouldBeTrue();

        user.UserName.ShouldBe($"deleted-{user.Id:N}");
        user.NormalizedUserName.ShouldBe($"deleted-{user.Id:N}".ToUpperInvariant());
        user.Email.ShouldBeNull();
        user.NormalizedEmail.ShouldBeNull();
        user.EmailConfirmed.ShouldBeFalse();
        user.PhoneNumber.ShouldBeNull();
        user.PhoneNumberConfirmed.ShouldBeFalse();
        user.PasswordHash.ShouldBeNull();
        user.TwoFactorEnabled.ShouldBeFalse();
        user.SecurityStamp.ShouldNotBe(securityStamp);
        user.LockoutEnabled.ShouldBeTrue();
        user.LockoutEnd.ShouldBe(DateTimeOffset.MaxValue);

        user.PhotoUrl.ShouldBeNull();
        user.PhotoStorageKey.ShouldBeNull();
        user.BannerPhotoUrl.ShouldBeNull();
        user.BannerStorageKey.ShouldBeNull();
        user.Skills.ShouldBeEmpty();
        user.Education.ShouldBeEmpty();
        user.Certificates.ShouldBeEmpty();
        user.SocialLinks.ShouldBeEmpty();
        user.RefreshTokens.ShouldBeEmpty();

        user.AccountDeletedAt.ShouldBe(Now);
        user.IsDeleted.ShouldBeTrue();
        user.IsDeletionPending.ShouldBeFalse();
    }

    [Fact]
    public void Anonymize_without_images_returns_no_keys()
    {
        var user = NewUser();
        user.SetImage(ProfileImageKind.Banner, "https://img/banner", "banner-key");

        user.Anonymize(Now).ShouldBe(["banner-key"]);
        NewUser().Anonymize(Now).ShouldBeEmpty();
    }

    [Fact]
    public void Anonymize_after_a_request_keeps_the_schedule_and_ends_the_pending_state()
    {
        var user = NewUser();
        user.RequestDeletion(Now);
        var runAt = Now.AddDays(14);

        user.Anonymize(runAt);

        user.DeletionRequestedAt.ShouldBe(Now);
        user.DeletionScheduledFor.ShouldBe(Now.AddDays(14));
        user.AccountDeletedAt.ShouldBe(runAt);
        user.IsDeletionPending.ShouldBeFalse();
        user.IsDeleted.ShouldBeTrue();
    }

    [Fact]
    public void Anonymize_without_a_request_records_the_deletion_time_as_the_schedule()
    {
        var user = NewUser();

        user.Anonymize(Now);

        user.DeletionScheduledFor.ShouldBe(Now);
        user.AccountDeletedAt.ShouldBe(Now);
        user.IsDeletionPending.ShouldBeFalse();
    }

    [Fact]
    public void A_deleted_account_cannot_request_or_cancel_deletion()
    {
        var user = NewUser();
        user.Anonymize(Now);

        user.RequestDeletion(Now.AddDays(1)).Error.ShouldBe(UserErrors.NotFound);
        user.CancelDeletion().Error.ShouldBe(UserErrors.DeletionNotRequested);
        user.AccountDeletedAt.ShouldBe(Now);
        user.DeletionScheduledFor.ShouldBe(Now);
    }
}
