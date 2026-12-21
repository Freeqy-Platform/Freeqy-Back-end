using Freeqy.Domain.Common;
using Freeqy.Domain.Projects;

namespace Freeqy.Domain.Showcases;

public static class ShowcaseErrors
{
    public static readonly Error NotFound = Error.NotFound("Showcase.NotFound", "Showcase not found.");
    public static readonly Error RemovedByAdmin = Error.Conflict("Showcase.RemovedByAdmin", "An admin took this showcase down after a report. It can't be published until an admin restores it.");
    public static readonly Error NotAllowed = Error.Forbidden("Showcase.NotAllowed", "Only the project's Owner and Leads can edit its showcase.");
    public static readonly Error NotAMember = Error.Forbidden("Showcase.NotAMember", "Only the project's members and supervisors see the showcase before it is live.");
    public static readonly Error ImageNotFound = Error.NotFound("Showcase.ImageNotFound", "Image not found.");
    public static readonly Error TooManyImages = Error.Conflict("Showcase.TooManyImages", $"A showcase has at most {ProjectShowcase.MaxImages} images.");
    public static readonly Error SummaryRequired = Error.Validation("Showcase.SummaryRequired", "Write a summary before publishing the showcase.");
    public static readonly Error InvalidOrder = Error.Validation("Showcase.InvalidOrder", "List every image of the showcase exactly once.");
    public static readonly Error UnsupportedImage = Error.Validation("Showcase.UnsupportedImage", "Upload a JPEG, PNG or WebP image.");
}

/// <summary>An extra link on a showcase (a video, a Figma file...).</summary>
public sealed record ShowcaseLinkInput(string Label, string Url);

/// <summary>The editable text of a showcase. Empty strings are stored as null.</summary>
public sealed record ShowcaseDetails(string? Summary, string? Body, string? DemoUrl, string? RepoUrl, IReadOnlyList<ShowcaseLinkInput> Links);

/// <summary>
/// The public page of a finished project: summary, markdown body, demo and repo links, extra links and images. Rules:
/// <list type="bullet">
/// <item>One per project. Managers draft it at any time; it is live only when published and the project is Public and
/// Completed (<see cref="ShowcaseRules.IsLive"/>). Otherwise the public page is 404, and the showcase is kept.</item>
/// <item>Publishing needs a summary.</item>
/// <item>Up to 8 images, ordered (contiguous 0-based <see cref="ShowcaseImage.Position"/>), exactly one cover while
/// there are any: the first image becomes the cover, and removing the cover passes it to the first remaining one.</item>
/// <item>Up to 5 extra links. Images are public files (the page is public).</item>
/// </list>
/// </summary>
public sealed class ProjectShowcase : Entity, IAuditable
{
    public const int SummaryMaxLength = 300;
    public const int BodyMaxLength = 10_000;
    public const int UrlMaxLength = 1024;
    public const int LinkLabelMaxLength = 50;
    public const int CaptionMaxLength = 200;
    public const int MaxImages = 8;
    public const int MaxLinks = 5;

    private readonly List<ShowcaseImage> _images = [];
    private readonly List<ShowcaseLink> _links = [];

    private ProjectShowcase() { }

    public Guid ProjectId { get; private set; }
    public string? Summary { get; private set; }
    public string? Body { get; private set; }
    public string? DemoUrl { get; private set; }
    public string? RepoUrl { get; private set; }
    public bool IsPublished { get; private set; }
    public DateTime? PublishedAt { get; private set; }

    /// <summary>
    /// Set when an admin unpublished the showcase after a report. It can't be published again until an admin restores it.
    /// </summary>
    public DateTime? RemovedByAdminAt { get; private set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public IReadOnlyCollection<ShowcaseImage> Images => _images.AsReadOnly();
    public IReadOnlyCollection<ShowcaseLink> Links => _links.AsReadOnly();

    public ShowcaseImage? Cover => _images.FirstOrDefault(i => i.IsCover);

    public static ProjectShowcase Create(Guid projectId) => new() { ProjectId = projectId };

    public void Update(ShowcaseDetails details)
    {
        if (details.Links.Count > MaxLinks)
            throw new ArgumentException($"A showcase has at most {MaxLinks} links.", nameof(details));

        Summary = Clean(details.Summary);
        Body = Clean(details.Body);
        DemoUrl = Clean(details.DemoUrl);
        RepoUrl = Clean(details.RepoUrl);

        _links.Clear();
        foreach (var (link, index) in details.Links.Select((l, i) => (l, i)))
            _links.Add(new ShowcaseLink(Id, link.Label.Trim(), link.Url.Trim(), index));

        // Clearing the summary of a published showcase unpublishes it: it can't be live without one
        if (Summary is null)
            IsPublished = false;
    }

    public Result Publish(DateTime now)
    {
        if (RemovedByAdminAt is not null)
            return ShowcaseErrors.RemovedByAdmin;

        if (Summary is null)
            return ShowcaseErrors.SummaryRequired;

        if (!IsPublished)
        {
            IsPublished = true;
            PublishedAt = now;
        }

        return Result.Success();
    }

    public void Unpublish() => IsPublished = false;

    /// <summary>An admin takes it down after a report: unpublished, and the managers can't publish it again.</summary>
    public void RemoveByAdmin(DateTime now)
    {
        IsPublished = false;
        RemovedByAdminAt ??= now;
    }

    /// <summary>An admin lifts <see cref="RemoveByAdmin"/>. It stays unpublished until a manager publishes it.</summary>
    public void Restore() => RemovedByAdminAt = null;

    public Result<ShowcaseImage> AddImage(string storageKey, string url, string? caption, Guid uploadedById, DateTime now)
    {
        var check = CanAddImage();
        if (check.IsFailure)
            return check.Error;

        var image = new ShowcaseImage(Id, storageKey, url, Clean(caption), _images.Count, isCover: _images.Count == 0, uploadedById, now);
        _images.Add(image);
        return image;
    }

    /// <summary>Checked before uploading, so a refused image is never stored.</summary>
    public Result CanAddImage() => _images.Count >= MaxImages ? ShowcaseErrors.TooManyImages : Result.Success();

    public Result SetCaption(Guid imageId, string? caption)
    {
        if (Find(imageId) is not { } image)
            return ShowcaseErrors.ImageNotFound;

        image.Caption = Clean(caption);
        return Result.Success();
    }

    public Result SetCover(Guid imageId)
    {
        if (Find(imageId) is null)
            return ShowcaseErrors.ImageNotFound;

        foreach (var image in _images)
            image.IsCover = image.Id == imageId;
        return Result.Success();
    }

    /// <summary><paramref name="imageIds"/> must list every image once, in the new order.</summary>
    public Result Reorder(IReadOnlyList<Guid> imageIds)
    {
        if (imageIds.Count != _images.Count || imageIds.Distinct().Count() != imageIds.Count || imageIds.Any(id => Find(id) is null))
            return ShowcaseErrors.InvalidOrder;

        for (var i = 0; i < imageIds.Count; i++)
            Find(imageIds[i])!.Position = i;
        return Result.Success();
    }

    /// <summary>Removes the image and returns its storage key for the caller to delete after saving.</summary>
    public Result<string> RemoveImage(Guid imageId)
    {
        if (Find(imageId) is not { } image)
            return ShowcaseErrors.ImageNotFound;

        _images.Remove(image);
        var ordered = _images.OrderBy(i => i.Position).ToList();
        for (var i = 0; i < ordered.Count; i++)
            ordered[i].Position = i;

        if (image.IsCover && ordered.Count > 0)
            ordered[0].IsCover = true;

        return image.StorageKey;
    }

    private ShowcaseImage? Find(Guid imageId) => _images.FirstOrDefault(i => i.Id == imageId);

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}

public sealed class ShowcaseImage : Entity
{
    private ShowcaseImage() { }

    internal ShowcaseImage(Guid showcaseId, string storageKey, string url, string? caption, int position, bool isCover, Guid uploadedById, DateTime now)
    {
        ShowcaseId = showcaseId;
        StorageKey = storageKey;
        Url = url;
        Caption = caption;
        Position = position;
        IsCover = isCover;
        UploadedById = uploadedById;
        CreatedAt = now;
    }

    public Guid ShowcaseId { get; private set; }
    public string StorageKey { get; private set; } = string.Empty;
    public string Url { get; private set; } = string.Empty;
    public string? Caption { get; internal set; }
    public int Position { get; internal set; }
    public bool IsCover { get; internal set; }
    public Guid UploadedById { get; private set; }
    public DateTime CreatedAt { get; private set; }
}

public sealed class ShowcaseLink : Entity
{
    private ShowcaseLink() { }

    internal ShowcaseLink(Guid showcaseId, string label, string url, int position)
    {
        ShowcaseId = showcaseId;
        Label = label;
        Url = url;
        Position = position;
    }

    public Guid ShowcaseId { get; private set; }
    public string Label { get; private set; } = string.Empty;
    public string Url { get; private set; } = string.Empty;
    public int Position { get; private set; }
}

public static class ShowcaseRules
{
    /// <summary>The public page shows a showcase only when it is published and its project is Public and Completed.</summary>
    public static bool IsLive(bool isPublished, ProjectVisibility visibility, ProjectStatus status) =>
        isPublished && visibility == ProjectVisibility.Public && status == ProjectStatus.Completed;

    /// <summary>Same, and a project suspended by an admin is never live.</summary>
    public static bool IsLive(bool isPublished, Project project) =>
        IsLive(isPublished, project.Visibility, project.Status) && !project.IsSuspended;
}
