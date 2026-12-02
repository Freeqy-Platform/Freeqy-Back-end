using FluentValidation;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Catalog;
using Freeqy.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Catalog;

/// <summary>
/// Admin: renames an item or turns it on/off. Deactivated items disappear from the public lists and
/// can't be newly picked, but stay on the profiles and projects that already use them.
/// </summary>
public sealed record UpdateCatalogItemCommand(CatalogKind Kind, Guid Id, string Name, bool IsActive) : ICommand<CatalogItemResponse>;

internal sealed class UpdateCatalogItemCommandValidator : AbstractValidator<UpdateCatalogItemCommand>
{
    public UpdateCatalogItemCommandValidator()
    {
        RuleFor(x => x.Kind).IsInEnum();
        RuleFor(x => x.Name).CatalogName();
    }
}

public sealed class UpdateCatalogItemCommandHandler(IApplicationDbContext db)
    : ICommandHandler<UpdateCatalogItemCommand, CatalogItemResponse>
{
    public async ValueTask<Result<CatalogItemResponse>> Handle(UpdateCatalogItemCommand command, CancellationToken cancellationToken)
    {
        var item = await db.Query(command.Kind).FirstOrDefaultAsync(x => x.Id == command.Id, cancellationToken);
        if (item is null)
            return CatalogErrors.NotFound;

        if (await db.NameTakenAsync(command.Kind, command.Name, exceptId: item.Id, cancellationToken))
            return CatalogErrors.DuplicateName;

        item.Rename(command.Name);
        if (command.IsActive)
            item.Activate();
        else
            item.Deactivate();

        await db.SaveChangesAsync(cancellationToken);

        return CatalogItemResponse.From(item);
    }
}
