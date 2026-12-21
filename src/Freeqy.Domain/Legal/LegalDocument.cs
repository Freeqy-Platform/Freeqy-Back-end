using Freeqy.Domain.Common;

namespace Freeqy.Domain.Legal;

public enum LegalDocumentType
{
    Terms = 1,
    Privacy = 2
}

public static class LegalErrors
{
    public static readonly Error NotFound = Error.NotFound("Legal.NotFound", "No version of this document has been published yet.");
    public static readonly Error NotCurrent = Error.Conflict("Legal.NotCurrent", "A newer version was published. Read and accept the current one.");
    public static readonly Error ContentRequired = Error.Validation("Legal.ContentRequired", "Give the document's text, a link to it, or both.");
    public static readonly Error VersionNotGreater = Error.Conflict("Legal.VersionNotGreater", "That version number is already used or older than the current version. Use a higher one.");
}

/// <summary>
/// One published version of the terms of use or the privacy policy. Versions count up per type (1, 2, 3...) and are
/// never edited: a change is a new version, which users then accept. The latest one per type is current.
/// </summary>
public sealed class LegalDocument : Entity
{
    public const int TitleMaxLength = 200;
    public const int ContentMaxLength = 100_000;
    public const int UrlMaxLength = 1024;
    public const int SummaryMaxLength = 1000;

    private LegalDocument() { }

    public LegalDocumentType Type { get; private set; }
    public int Version { get; private set; }
    public string Title { get; private set; } = string.Empty;

    /// <summary>Markdown, rendered by the client. Optional when <see cref="Url"/> is set.</summary>
    public string? Content { get; private set; }

    public string? Url { get; private set; }

    /// <summary>What changed since the previous version, shown when asking users to accept again.</summary>
    public string? ChangeSummary { get; private set; }

    public DateTime PublishedAt { get; private set; }
    public Guid PublishedById { get; private set; }

    /// <summary><paramref name="version"/> is the next number for the type (the handler reads the latest one).</summary>
    public static Result<LegalDocument> Publish(
        LegalDocumentType type, int version, string title, string? content, string? url, string? changeSummary, Guid publishedById, DateTime now)
    {
        content = Clean(content);
        url = Clean(url);
        if (content is null && url is null)
            return LegalErrors.ContentRequired;

        return new LegalDocument
        {
            Type = type,
            Version = version,
            Title = title.Trim(),
            Content = content,
            Url = url,
            ChangeSummary = Clean(changeSummary),
            PublishedAt = now,
            PublishedById = publishedById
        };
    }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}

/// <summary>
/// A user accepted one version of a document. Kept when newer versions come out, as a record of what they agreed to.
/// Kept when the account is deleted, as proof of what it agreed to; the IP address is cleared then.
/// </summary>
public sealed class LegalAcceptance : Entity
{
    public const int IpAddressMaxLength = 45;

    private LegalAcceptance() { }

    public Guid UserId { get; private set; }
    public Guid DocumentId { get; private set; }
    public LegalDocumentType Type { get; private set; }
    public int Version { get; private set; }
    public DateTime AcceptedAt { get; private set; }
    public string? IpAddress { get; private set; }

    public static LegalAcceptance Create(Guid userId, LegalDocument document, string? ipAddress, DateTime now) =>
        new()
        {
            UserId = userId,
            DocumentId = document.Id,
            Type = document.Type,
            Version = document.Version,
            AcceptedAt = now,
            IpAddress = ipAddress is { Length: > IpAddressMaxLength } ? ipAddress[..IpAddressMaxLength] : ipAddress
        };
}
