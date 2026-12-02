using Freeqy.Application.Abstractions.Storage;
using Freeqy.Domain.Catalog;
using Freeqy.Domain.Users;

namespace Freeqy.Application.UnitTests.Users;

public class ProfileDomainTests
{
    [Fact]
    public void Catalog_names_are_cleaned_and_normalized()
    {
        CatalogItem.Clean("  ASP.NET    Core ").ShouldBe("ASP.NET Core");
        CatalogItem.Normalize("  asp.net core").ShouldBe("ASP.NET CORE");

        var skill = Skill.Create(" react ");
        skill.Name.ShouldBe("react");
        skill.NormalizedName.ShouldBe("REACT");
        skill.IsApproved.ShouldBeTrue();
    }

    [Fact]
    public void Suggested_skill_is_pending_until_approved_once()
    {
        var userId = Guid.NewGuid();
        var skill = Skill.Suggest("Svelte", userId);

        skill.Status.ShouldBe(SkillStatus.Pending);
        skill.SuggestedById.ShouldBe(userId);

        skill.Approve().IsSuccess.ShouldBeTrue();
        skill.Approve().Error.ShouldBe(CatalogErrors.SkillNotPending);
    }

    [Fact]
    public void SetSkills_keeps_existing_links_and_applies_the_difference()
    {
        var user = User.Create("a@b.test", "ab", "A", "B");
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();

        user.SetSkills([a, b]);
        var linkA = user.Skills.Single(s => s.SkillId == a);

        user.SetSkills([a, c, c]);

        user.Skills.Select(s => s.SkillId).ShouldBe([a, c], ignoreOrder: true);
        user.Skills.Single(s => s.SkillId == a).ShouldBeSameAs(linkA);
    }

    [Fact]
    public void Replacing_an_image_returns_the_old_storage_key()
    {
        var user = User.Create("a@b.test", "ab", "A", "B");

        user.SetImage(ProfileImageKind.Photo, "https://img/1", "key-1").ShouldBeNull();
        user.SetImage(ProfileImageKind.Photo, "https://img/2", "key-2").ShouldBe("key-1");
        user.PhotoUrl.ShouldBe("https://img/2");
        user.BannerPhotoUrl.ShouldBeNull();

        user.RemoveImage(ProfileImageKind.Photo).ShouldBe("key-2");
        user.PhotoUrl.ShouldBeNull();
        user.RemoveImage(ProfileImageKind.Photo).ShouldBeNull();
    }

    [Fact]
    public void Profile_update_trims_and_clears_empty_values()
    {
        var user = User.Create("a@b.test", "ab", "A", "B");

        user.UpdateProfile(new ProfileDetails(" Mona ", " Ali ", "  ", UserAvailability.Busy, null, true, " Cairo University ", "", 2027));

        user.FirstName.ShouldBe("Mona");
        user.Summary.ShouldBeNull();
        user.University.ShouldBe("Cairo University");
        user.Faculty.ShouldBeNull();
        user.IsStudent.ShouldBeTrue();
    }

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, true)]                                   // JPEG
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0 }, true)]       // PNG
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4, 0x57, 0x45, 0x42, 0x50 }, true)] // WebP
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 }, false)]                     // GIF
    [InlineData(new byte[] { 0x3C, 0x73, 0x76, 0x67 }, false)]                                 // "<svg"
    [InlineData(new byte[0], false)]
    public void Images_are_recognized_by_signature(byte[] header, bool expected)
    {
        ImageFiles.IsImage(header).ShouldBe(expected);
    }
}
