using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Legal;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Legal;

/// <summary>One published version of the terms of use or the privacy policy.</summary>
public sealed record LegalDocumentResponse(
    Guid Id,
    LegalDocumentType Type,
    int Version,
    string Title,
    string? Content,
    string? Url,
    string? ChangeSummary,
    DateTime PublishedAt);

/// <summary>A version in the history list (without the text).</summary>
public sealed record LegalDocumentVersionResponse(
    Guid Id,
    int Version,
    string Title,
    string? Url,
    string? ChangeSummary,
    DateTime PublishedAt);

internal static class LegalQueries
{
    /// <summary>The current (latest) version of each document type.</summary>
    public static IQueryable<LegalDocument> CurrentDocuments(this IApplicationDbContext db) =>
        db.LegalDocuments.Where(d => !db.LegalDocuments.Any(o => o.Type == d.Type && o.Version > d.Version));

    /// <summary>True when a current document exists that the user hasn't accepted.</summary>
    public static Task<bool> MustAcceptAsync(this IApplicationDbContext db, Guid userId, CancellationToken cancellationToken) =>
        db.CurrentDocuments().AnyAsync(
            d => !db.LegalAcceptances.Any(a => a.UserId == userId && a.DocumentId == d.Id), cancellationToken);

    /// <summary>
    /// Adds acceptances for the given documents the user hasn't accepted yet (without saving). Returns how many were added.
    /// </summary>
    public static async Task<int> AddAcceptancesAsync(
        this IApplicationDbContext db, Guid userId, IReadOnlyCollection<LegalDocument> documents, string? ipAddress, DateTime now,
        CancellationToken cancellationToken)
    {
        var ids = documents.Select(d => d.Id).ToList();
        var accepted = await db.LegalAcceptances
            .Where(a => a.UserId == userId && ids.Contains(a.DocumentId))
            .Select(a => a.DocumentId)
            .ToListAsync(cancellationToken);

        var added = 0;
        foreach (var document in documents.Where(d => !accepted.Contains(d.Id)))
        {
            db.LegalAcceptances.Add(LegalAcceptance.Create(userId, document, ipAddress, now));
            added++;
        }

        return added;
    }

    public static LegalDocumentResponse ToResponse(this LegalDocument d) =>
        new(d.Id, d.Type, d.Version, d.Title, d.Content, d.Url, d.ChangeSummary, d.PublishedAt);
}

// ---------- Current ----------

/// <summary>The current version of a document. 404 when none was published.</summary>
public sealed record GetCurrentLegalDocumentQuery(LegalDocumentType Type) : IQuery<LegalDocumentResponse>;

public sealed class GetCurrentLegalDocumentQueryHandler(IApplicationDbContext db)
    : IQueryHandler<GetCurrentLegalDocumentQuery, LegalDocumentResponse>
{
    public async ValueTask<Result<LegalDocumentResponse>> Handle(GetCurrentLegalDocumentQuery query, CancellationToken cancellationToken)
    {
        var document = await db.LegalDocuments
            .AsNoTracking()
            .Where(d => d.Type == query.Type)
            .OrderByDescending(d => d.Version)
            .FirstOrDefaultAsync(cancellationToken);

        return document is null ? LegalErrors.NotFound : document.ToResponse();
    }
}

// ---------- Versions ----------

/// <summary>Every published version of a document, newest first (empty when none).</summary>
public sealed record ListLegalDocumentVersionsQuery(LegalDocumentType Type) : IQuery<IReadOnlyList<LegalDocumentVersionResponse>>;

public sealed class ListLegalDocumentVersionsQueryHandler(IApplicationDbContext db)
    : IQueryHandler<ListLegalDocumentVersionsQuery, IReadOnlyList<LegalDocumentVersionResponse>>
{
    public async ValueTask<Result<IReadOnlyList<LegalDocumentVersionResponse>>> Handle(
        ListLegalDocumentVersionsQuery query, CancellationToken cancellationToken)
    {
        var versions = await db.LegalDocuments
            .AsNoTracking()
            .Where(d => d.Type == query.Type)
            .OrderByDescending(d => d.Version)
            .Select(d => new LegalDocumentVersionResponse(d.Id, d.Version, d.Title, d.Url, d.ChangeSummary, d.PublishedAt))
            .ToListAsync(cancellationToken);

        return versions;
    }
}

// ---------- Publish (admins) ----------

/// <summary>
/// Publishes a new version, which becomes current at once and makes every user who hasn't accepted it see
/// <c>mustAcceptTerms</c>. <paramref name="Version"/> defaults to the next number; a given one must be higher than the
/// current version (else 409). Content (markdown), a link, or both.
/// </summary>
public sealed record PublishLegalDocumentCommand(
    LegalDocumentType Type,
    int? Version,
    string Title,
    string? Content,
    string? Url,
    string? ChangeSummary) : ICommand<LegalDocumentResponse>;

internal sealed class PublishLegalDocumentCommandValidator : AbstractValidator<PublishLegalDocumentCommand>
{
    public PublishLegalDocumentCommandValidator()
    {
        RuleFor(x => x.Type).IsInEnum();
        RuleFor(x => x.Version).GreaterThan(0).When(x => x.Version is not null);
        RuleFor(x => x.Title).NotEmpty().MaximumLength(LegalDocument.TitleMaxLength);
        RuleFor(x => x.Content).MaximumLength(LegalDocument.ContentMaxLength);
        RuleFor(x => x.Url!)
            .MaximumLength(LegalDocument.UrlMaxLength)
            .Must(u => Uri.TryCreate(u.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            .WithMessage("Url must be an http or https link.")
            .When(x => !string.IsNullOrWhiteSpace(x.Url));
        RuleFor(x => x.ChangeSummary).MaximumLength(LegalDocument.SummaryMaxLength);
    }
}

public sealed class PublishLegalDocumentCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<PublishLegalDocumentCommand, LegalDocumentResponse>
{
    public async ValueTask<Result<LegalDocumentResponse>> Handle(PublishLegalDocumentCommand command, CancellationToken cancellationToken)
    {
        var current = await db.LegalDocuments
            .Where(d => d.Type == command.Type)
            .MaxAsync(d => (int?)d.Version, cancellationToken) ?? 0;

        var version = command.Version ?? current + 1;
        if (version <= current)
            return LegalErrors.VersionNotGreater;

        var document = LegalDocument.Publish(
            command.Type, version, command.Title, command.Content, command.Url, command.ChangeSummary,
            currentUser.Id!.Value, timeProvider.GetUtcNow().UtcDateTime);
        if (document.IsFailure)
            return document.Error;

        db.LegalDocuments.Add(document.Value);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The unique (Type, Version) index caught a concurrent publish
            return LegalErrors.VersionNotGreater;
        }

        return document.Value.ToResponse();
    }
}

// ---------- Accept ----------

/// <summary>
/// The caller accepts documents, by id or by type (the current version of each type). Idempotent. An id that isn't the
/// current version of its type is 409 <c>Legal.NotCurrent</c>; an unknown id, or a type with nothing published, is 404.
/// <paramref name="IpAddress"/> is set by the API from the request.
/// </summary>
public sealed record AcceptLegalDocumentsCommand(
    IReadOnlyList<Guid>? DocumentIds,
    IReadOnlyList<LegalDocumentType>? Types,
    string? IpAddress) : ICommand;

internal sealed class AcceptLegalDocumentsCommandValidator : AbstractValidator<AcceptLegalDocumentsCommand>
{
    public AcceptLegalDocumentsCommandValidator()
    {
        RuleFor(x => x)
            .Must(x => x.DocumentIds is { Count: > 0 } || x.Types is { Count: > 0 })
            .WithName("DocumentIds")
            .WithMessage("Give the documents to accept, by id or by type.");
        RuleFor(x => x.DocumentIds).Must(ids => ids!.Count <= 10).When(x => x.DocumentIds is not null)
            .WithMessage("At most 10 documents.");
        RuleForEach(x => x.DocumentIds).NotEmpty();
        RuleForEach(x => x.Types).IsInEnum();
    }
}

public sealed class AcceptLegalDocumentsCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<AcceptLegalDocumentsCommand>
{
    public async ValueTask<Result> Handle(AcceptLegalDocumentsCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var documents = new List<LegalDocument>();

        if (command.DocumentIds is { Count: > 0 })
        {
            var ids = command.DocumentIds.Distinct().ToList();
            var found = await db.LegalDocuments.Where(d => ids.Contains(d.Id)).ToListAsync(cancellationToken);
            if (found.Count != ids.Count)
                return LegalErrors.NotFound;

            var currentIds = await db.CurrentDocuments().Select(d => d.Id).ToListAsync(cancellationToken);
            if (found.Any(d => !currentIds.Contains(d.Id)))
                return LegalErrors.NotCurrent;

            documents.AddRange(found);
        }

        if (command.Types is { Count: > 0 })
        {
            var types = command.Types.Distinct().ToList();
            var current = await db.CurrentDocuments().Where(d => types.Contains(d.Type)).ToListAsync(cancellationToken);
            if (current.Count != types.Count)
                return LegalErrors.NotFound;

            documents.AddRange(current.Where(d => documents.All(x => x.Id != d.Id)));
        }

        var added = await db.AddAcceptancesAsync(userId, documents, command.IpAddress, timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
        if (added == 0)
            return Result.Success();

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // A concurrent request recorded the same acceptance (unique UserId + DocumentId): already accepted
        }

        return Result.Success();
    }
}
