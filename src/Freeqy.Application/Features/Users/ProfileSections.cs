using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Users;

// Each section is replaced as a whole: the client sends the full list it wants to keep.

// ---------- Skills ----------

/// <summary>
/// Sets the profile's skills. New ones must be active catalog skills (approved, or pending suggestions,
/// which only show publicly once approved). Skills already on the profile can stay even if deactivated.
/// </summary>
public sealed record SetMySkillsCommand(IReadOnlyList<Guid> SkillIds) : ICommand;

internal sealed class SetMySkillsCommandValidator : AbstractValidator<SetMySkillsCommand>
{
    public SetMySkillsCommandValidator()
    {
        RuleFor(x => x.SkillIds).NotNull()
            .Must(ids => ids.Distinct().Count() <= User.MaxSkills)
            .WithMessage($"A profile can have at most {User.MaxSkills} skills.");
    }
}

public sealed class SetMySkillsCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<SetMySkillsCommand>
{
    public async ValueTask<Result> Handle(SetMySkillsCommand command, CancellationToken cancellationToken)
    {
        var user = await db.Users.Include(u => u.Skills).FirstOrDefaultAsync(u => u.Id == currentUser.Id, cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        var wanted = command.SkillIds.Distinct().ToList();
        var added = wanted.Except(user.Skills.Select(s => s.SkillId)).ToList();

        if (added.Count > 0)
        {
            var usable = await db.Skills.CountAsync(s => added.Contains(s.Id) && s.IsActive, cancellationToken);
            if (usable != added.Count)
                return UserErrors.SkillsNotUsable;
        }

        user.SetSkills(wanted);
        await db.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }
}

// ---------- Education ----------

public sealed record EducationRequest(
    string Institution, string? Degree, string? FieldOfStudy,
    DateOnly? StartDate, DateOnly? EndDate, string? Grade, string? Description);

public sealed record ReplaceMyEducationCommand(IReadOnlyList<EducationRequest> Entries) : ICommand;

internal sealed class ReplaceMyEducationCommandValidator : AbstractValidator<ReplaceMyEducationCommand>
{
    public ReplaceMyEducationCommandValidator()
    {
        RuleFor(x => x.Entries).NotNull()
            .Must(e => e.Count <= User.MaxEducation).WithMessage($"At most {User.MaxEducation} entries.");

        RuleForEach(x => x.Entries).ChildRules(entry =>
        {
            entry.RuleFor(e => e.Institution).NotEmpty().MaximumLength(200);
            entry.RuleFor(e => e.Degree).MaximumLength(100);
            entry.RuleFor(e => e.FieldOfStudy).MaximumLength(100);
            entry.RuleFor(e => e.Grade).MaximumLength(20);
            entry.RuleFor(e => e.Description).MaximumLength(1000);
            entry.RuleFor(e => e.EndDate).GreaterThanOrEqualTo(e => e.StartDate)
                .When(e => e.StartDate is not null && e.EndDate is not null)
                .WithMessage("End date can't be before the start date.");
        });
    }
}

public sealed class ReplaceMyEducationCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<ReplaceMyEducationCommand>
{
    public async ValueTask<Result> Handle(ReplaceMyEducationCommand command, CancellationToken cancellationToken)
    {
        var user = await db.Users.Include(u => u.Education).FirstOrDefaultAsync(u => u.Id == currentUser.Id, cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        user.ReplaceEducation(command.Entries.Select(e =>
            new EducationDetails(e.Institution, e.Degree, e.FieldOfStudy, e.StartDate, e.EndDate, e.Grade, e.Description)));

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Certificates ----------

public sealed record CertificateRequest(
    string Name, string? Issuer, DateOnly? IssueDate, DateOnly? ExpirationDate,
    string? CredentialId, string? CredentialUrl);

public sealed record ReplaceMyCertificatesCommand(IReadOnlyList<CertificateRequest> Entries) : ICommand;

internal sealed class ReplaceMyCertificatesCommandValidator : AbstractValidator<ReplaceMyCertificatesCommand>
{
    public ReplaceMyCertificatesCommandValidator()
    {
        RuleFor(x => x.Entries).NotNull()
            .Must(e => e.Count <= User.MaxCertificates).WithMessage($"At most {User.MaxCertificates} certificates.");

        RuleForEach(x => x.Entries).ChildRules(entry =>
        {
            entry.RuleFor(c => c.Name).NotEmpty().MaximumLength(200);
            entry.RuleFor(c => c.Issuer).MaximumLength(200);
            entry.RuleFor(c => c.CredentialId).MaximumLength(200);
            entry.RuleFor(c => c.CredentialUrl!).HttpUrl().When(c => !string.IsNullOrWhiteSpace(c.CredentialUrl));
            entry.RuleFor(c => c.ExpirationDate).GreaterThanOrEqualTo(c => c.IssueDate)
                .When(c => c.IssueDate is not null && c.ExpirationDate is not null)
                .WithMessage("Expiration date can't be before the issue date.");
        });
    }
}

public sealed class ReplaceMyCertificatesCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<ReplaceMyCertificatesCommand>
{
    public async ValueTask<Result> Handle(ReplaceMyCertificatesCommand command, CancellationToken cancellationToken)
    {
        var user = await db.Users.Include(u => u.Certificates).FirstOrDefaultAsync(u => u.Id == currentUser.Id, cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        user.ReplaceCertificates(command.Entries.Select(c =>
            new CertificateDetails(c.Name, c.Issuer, c.IssueDate, c.ExpirationDate, c.CredentialId, c.CredentialUrl)));

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Social links ----------

public sealed record SocialLinkRequest(SocialPlatform Platform, string Url);

/// <summary>At most one link per platform.</summary>
public sealed record ReplaceMySocialLinksCommand(IReadOnlyList<SocialLinkRequest> Links) : ICommand;

internal sealed class ReplaceMySocialLinksCommandValidator : AbstractValidator<ReplaceMySocialLinksCommand>
{
    public ReplaceMySocialLinksCommandValidator()
    {
        RuleFor(x => x.Links).NotNull()
            .Must(links => links.Select(l => l.Platform).Distinct().Count() == links.Count)
            .WithMessage("Only one link per platform.");

        RuleForEach(x => x.Links).ChildRules(link =>
        {
            link.RuleFor(l => l.Platform).IsInEnum();
            link.RuleFor(l => l.Url).HttpUrl();
        });
    }
}

public sealed class ReplaceMySocialLinksCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<ReplaceMySocialLinksCommand>
{
    public async ValueTask<Result> Handle(ReplaceMySocialLinksCommand command, CancellationToken cancellationToken)
    {
        var user = await db.Users.Include(u => u.SocialLinks).FirstOrDefaultAsync(u => u.Id == currentUser.Id, cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        user.ReplaceSocialLinks(command.Links.Select(l => (l.Platform, l.Url)));

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

internal static class ProfileRules
{
    public const int UrlMaxLength = 1024;

    /// <summary>An absolute http(s) URL. Blocks javascript: and data: links that would be rendered on profiles.</summary>
    public static IRuleBuilderOptions<T, string> HttpUrl<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty()
            .MaximumLength(UrlMaxLength)
            .Must(url => Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
                         (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            .WithMessage("Must be a valid http or https URL.");
}
