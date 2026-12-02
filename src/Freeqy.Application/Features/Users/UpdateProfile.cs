using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Users;

/// <summary>
/// Replaces the basic profile fields. The phone number is private: it is only returned by GET /users/me.
/// </summary>
public sealed record UpdateProfileCommand(
    string FirstName,
    string LastName,
    string? Summary,
    UserAvailability Availability,
    Guid? TrackId,
    bool IsStudent,
    string? University,
    string? Faculty,
    int? GraduationYear,
    string? PhoneNumber) : ICommand;

internal sealed class UpdateProfileCommandValidator : AbstractValidator<UpdateProfileCommand>
{
    public UpdateProfileCommandValidator(TimeProvider timeProvider)
    {
        var maxYear = timeProvider.GetUtcNow().Year + 10;

        RuleFor(x => x.FirstName).NotEmpty().MaximumLength(100);
        RuleFor(x => x.LastName).NotEmpty().MaximumLength(100);
        RuleFor(x => x.Summary).MaximumLength(2000);
        RuleFor(x => x.Availability).IsInEnum();
        RuleFor(x => x.University).MaximumLength(200);
        RuleFor(x => x.Faculty).MaximumLength(200);
        RuleFor(x => x.GraduationYear).InclusiveBetween(1950, maxYear);
        RuleFor(x => x.PhoneNumber)
            .Matches(@"^\+?[0-9\s\-().]{7,20}$").WithMessage("Phone number format is invalid.")
            .When(x => !string.IsNullOrWhiteSpace(x.PhoneNumber));
    }
}

public sealed class UpdateProfileCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<UpdateProfileCommand>
{
    public async ValueTask<Result> Handle(UpdateProfileCommand command, CancellationToken cancellationToken)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == currentUser.Id, cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        // Keeping a track that was later deactivated is fine; picking one now requires it to be active
        if (command.TrackId is { } trackId && trackId != user.TrackId &&
            !await db.Tracks.AnyAsync(t => t.Id == trackId && t.IsActive, cancellationToken))
            return UserErrors.TrackNotFound;

        user.UpdateProfile(new ProfileDetails(
            command.FirstName,
            command.LastName,
            command.Summary,
            command.Availability,
            command.TrackId,
            command.IsStudent,
            command.University,
            command.Faculty,
            command.GraduationYear));

        var phone = string.IsNullOrWhiteSpace(command.PhoneNumber) ? null : command.PhoneNumber.Trim();
        if (phone != user.PhoneNumber)
        {
            user.PhoneNumber = phone;
            user.PhoneNumberConfirmed = false;
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
