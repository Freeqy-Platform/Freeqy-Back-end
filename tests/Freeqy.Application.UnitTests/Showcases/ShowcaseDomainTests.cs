using Freeqy.Domain.Projects;
using Freeqy.Domain.Showcases;

namespace Freeqy.Application.UnitTests.Showcases;

public class ShowcaseDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _uploader = Guid.NewGuid();

    private static ShowcaseDetails Details(string? summary = "A study planner for students", params ShowcaseLinkInput[] links) =>
        new(summary, "## About\nBuilt with .NET", "https://demo.test", "https://github.com/acme/app", links);

    private ShowcaseImage Add(ProjectShowcase showcase, string name) =>
        showcase.AddImage($"key/{name}", $"https://img.test/{name}", null, _uploader, Now).Value;

    // ---------- Live ----------

    [Theory]
    [InlineData(true, ProjectVisibility.Public, ProjectStatus.Completed, true)]
    [InlineData(false, ProjectVisibility.Public, ProjectStatus.Completed, false)]
    [InlineData(true, ProjectVisibility.Private, ProjectStatus.Completed, false)]
    [InlineData(true, ProjectVisibility.Public, ProjectStatus.Active, false)]
    [InlineData(true, ProjectVisibility.Public, ProjectStatus.Archived, false)]
    public void Only_a_published_showcase_of_a_public_completed_project_is_live(
        bool published, ProjectVisibility visibility, ProjectStatus status, bool live) =>
        ShowcaseRules.IsLive(published, visibility, status).ShouldBe(live);

    // ---------- Text and publishing ----------

    [Fact]
    public void Update_trims_clears_blanks_and_replaces_links()
    {
        var showcase = ProjectShowcase.Create(Guid.NewGuid());
        showcase.Update(Details("  Planner  ", new ShowcaseLinkInput(" Video ", " https://youtu.be/x "), new ShowcaseLinkInput("Figma", "https://figma.com/f")));

        showcase.Summary.ShouldBe("Planner");
        showcase.Links.OrderBy(l => l.Position).Select(l => (l.Label, l.Url, l.Position))
            .ShouldBe([("Video", "https://youtu.be/x", 0), ("Figma", "https://figma.com/f", 1)]);

        showcase.Update(new ShowcaseDetails("Planner", " ", null, "", []));
        (showcase.Body, showcase.DemoUrl, showcase.RepoUrl).ShouldBe((null, null, null));
        showcase.Links.ShouldBeEmpty();
    }

    [Fact]
    public void More_than_five_links_are_refused()
    {
        var links = Enumerable.Range(0, 6).Select(i => new ShowcaseLinkInput($"L{i}", "https://x.test")).ToArray();
        Should.Throw<ArgumentException>(() => ProjectShowcase.Create(Guid.NewGuid()).Update(Details(links: links)));
    }

    [Fact]
    public void Publishing_needs_a_summary_and_clearing_it_unpublishes()
    {
        var showcase = ProjectShowcase.Create(Guid.NewGuid());
        showcase.Publish(Now).Error.ShouldBe(ShowcaseErrors.SummaryRequired);

        showcase.Update(Details());
        showcase.Publish(Now).IsSuccess.ShouldBeTrue();
        showcase.Publish(Now.AddDays(1)).IsSuccess.ShouldBeTrue();
        (showcase.IsPublished, showcase.PublishedAt).ShouldBe((true, (DateTime?)Now));

        showcase.Update(Details(summary: null));
        showcase.IsPublished.ShouldBeFalse();

        showcase.Update(Details());
        showcase.Publish(Now).IsSuccess.ShouldBeTrue();
        showcase.Unpublish();
        showcase.IsPublished.ShouldBeFalse();
    }

    // ---------- Images ----------

    [Fact]
    public void The_first_image_is_the_cover_and_eight_is_the_limit()
    {
        var showcase = ProjectShowcase.Create(Guid.NewGuid());
        var first = Add(showcase, "a");
        var second = Add(showcase, "b");

        (first.IsCover, first.Position, second.IsCover, second.Position).ShouldBe((true, 0, false, 1));
        showcase.Cover.ShouldBe(first);

        for (var i = 2; i < ProjectShowcase.MaxImages; i++)
            Add(showcase, $"img{i}");
        showcase.CanAddImage().Error.ShouldBe(ShowcaseErrors.TooManyImages);
        showcase.AddImage("k", "https://img.test/k", null, _uploader, Now).Error.ShouldBe(ShowcaseErrors.TooManyImages);
    }

    [Fact]
    public void Setting_the_cover_moves_it()
    {
        var showcase = ProjectShowcase.Create(Guid.NewGuid());
        var first = Add(showcase, "a");
        var second = Add(showcase, "b");

        showcase.SetCover(second.Id).IsSuccess.ShouldBeTrue();
        (first.IsCover, second.IsCover).ShouldBe((false, true));
        showcase.SetCover(Guid.NewGuid()).Error.ShouldBe(ShowcaseErrors.ImageNotFound);
    }

    [Fact]
    public void Reordering_needs_every_image_once()
    {
        var showcase = ProjectShowcase.Create(Guid.NewGuid());
        var a = Add(showcase, "a");
        var b = Add(showcase, "b");
        var c = Add(showcase, "c");

        showcase.Reorder([c.Id, a.Id]).Error.ShouldBe(ShowcaseErrors.InvalidOrder);
        showcase.Reorder([c.Id, a.Id, a.Id]).Error.ShouldBe(ShowcaseErrors.InvalidOrder);
        showcase.Reorder([c.Id, a.Id, Guid.NewGuid()]).Error.ShouldBe(ShowcaseErrors.InvalidOrder);

        showcase.Reorder([c.Id, a.Id, b.Id]).IsSuccess.ShouldBeTrue();
        (c.Position, a.Position, b.Position).ShouldBe((0, 1, 2));
    }

    [Fact]
    public void Removing_the_cover_passes_it_to_the_first_remaining_image_and_renumbers()
    {
        var showcase = ProjectShowcase.Create(Guid.NewGuid());
        var a = Add(showcase, "a");
        var b = Add(showcase, "b");
        var c = Add(showcase, "c");
        showcase.Reorder([b.Id, a.Id, c.Id]);

        showcase.RemoveImage(a.Id).Value.ShouldBe("key/a");
        (b.IsCover, b.Position, c.Position).ShouldBe((true, 0, 1));

        showcase.RemoveImage(a.Id).Error.ShouldBe(ShowcaseErrors.ImageNotFound);
        showcase.RemoveImage(b.Id);
        showcase.RemoveImage(c.Id);
        showcase.Cover.ShouldBeNull();
    }

    [Fact]
    public void Captions_are_trimmed_and_blank_ones_cleared()
    {
        var showcase = ProjectShowcase.Create(Guid.NewGuid());
        var image = Add(showcase, "a");

        showcase.SetCaption(image.Id, "  Home screen ").IsSuccess.ShouldBeTrue();
        image.Caption.ShouldBe("Home screen");
        showcase.SetCaption(image.Id, " ").IsSuccess.ShouldBeTrue();
        image.Caption.ShouldBeNull();
        showcase.SetCaption(Guid.NewGuid(), "x").Error.ShouldBe(ShowcaseErrors.ImageNotFound);
    }
}
