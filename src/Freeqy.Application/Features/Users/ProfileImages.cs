using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Domain.Common;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Users;

public sealed record ProfileImageResponse(string Url);

// ---------- Upload ----------

/// <summary>Uploads a new profile photo or banner (JPEG, PNG or WebP, up to 5 MB) and deletes the old file.</summary>
public sealed record UploadProfileImageCommand(ProfileImageKind Kind, FileUpload File) : ICommand<ProfileImageResponse>;

internal sealed class UploadProfileImageCommandValidator : AbstractValidator<UploadProfileImageCommand>
{
    public UploadProfileImageCommandValidator()
    {
        RuleFor(x => x.Kind).IsInEnum();
        RuleFor(x => x.File.Length)
            .GreaterThan(0).WithMessage("The file is empty.")
            .LessThanOrEqualTo(ImageFiles.MaxBytes).WithMessage($"The image must be {ImageFiles.MaxBytes / 1024 / 1024} MB or smaller.")
            .OverridePropertyName("File");
        RuleFor(x => x.File.ContentType)
            .Must(type => ImageFiles.AllowedContentTypes.Contains(type, StringComparer.OrdinalIgnoreCase))
            .WithMessage("Upload a JPEG, PNG or WebP image.")
            .OverridePropertyName("File");
    }
}

public sealed class UploadProfileImageCommandHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IFileStorage fileStorage,
    ILogger<UploadProfileImageCommandHandler> logger) : ICommandHandler<UploadProfileImageCommand, ProfileImageResponse>
{
    public async ValueTask<Result<ProfileImageResponse>> Handle(UploadProfileImageCommand command, CancellationToken cancellationToken)
    {
        // The declared content type is only a hint; the bytes decide
        if (!await ImageFiles.HasImageSignatureAsync(command.File.Content, cancellationToken))
            return UserErrors.UnsupportedImage;

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == currentUser.Id, cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        var folder = $"users/{user.Id}/{command.Kind.ToString().ToLowerInvariant()}";
        var stored = await fileStorage.UploadImageAsync(command.File, folder, cancellationToken);

        var previousKey = user.SetImage(command.Kind, stored.Url, stored.Key);
        await db.SaveChangesAsync(cancellationToken);

        await ProfileImageCleanup.DeleteQuietlyAsync(fileStorage, logger, previousKey, cancellationToken);

        return new ProfileImageResponse(stored.Url);
    }
}

// ---------- Remove ----------

public sealed record RemoveProfileImageCommand(ProfileImageKind Kind) : ICommand;

public sealed class RemoveProfileImageCommandHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IFileStorage fileStorage,
    ILogger<RemoveProfileImageCommandHandler> logger) : ICommandHandler<RemoveProfileImageCommand>
{
    public async ValueTask<Result> Handle(RemoveProfileImageCommand command, CancellationToken cancellationToken)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == currentUser.Id, cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        var previousKey = user.RemoveImage(command.Kind);
        if (previousKey is null)
            return Result.Success();

        await db.SaveChangesAsync(cancellationToken);
        await ProfileImageCleanup.DeleteQuietlyAsync(fileStorage, logger, previousKey, cancellationToken);

        return Result.Success();
    }
}

internal static class ProfileImageCleanup
{
    /// <summary>
    /// The profile already points at the new image, so a failed delete only leaves an orphaned file:
    /// log it instead of failing the request.
    /// </summary>
    public static async Task DeleteQuietlyAsync(IFileStorage storage, ILogger logger, string? key, CancellationToken cancellationToken)
    {
        if (key is null)
            return;

        try
        {
            await storage.DeleteAsync(key, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not delete old profile image {Key}", key);
        }
    }
}
