using FluentValidation;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Catalog;
using Freeqy.Domain.Common;

namespace Freeqy.Application.Features.Catalog;

/// <summary>Admin: adds an item. Skills created here are approved right away.</summary>
public sealed record CreateCatalogItemCommand(CatalogKind Kind, string Name) : ICommand<CatalogItemResponse>;

internal sealed class CreateCatalogItemCommandValidator : AbstractValidator<CreateCatalogItemCommand>
{
    public CreateCatalogItemCommandValidator()
    {
        RuleFor(x => x.Kind).IsInEnum();
        RuleFor(x => x.Name).CatalogName();
    }
}

public sealed class CreateCatalogItemCommandHandler(IApplicationDbContext db)
    : ICommandHandler<CreateCatalogItemCommand, CatalogItemResponse>
{
    public async ValueTask<Result<CatalogItemResponse>> Handle(CreateCatalogItemCommand command, CancellationToken cancellationToken)
    {
        if (await db.NameTakenAsync(command.Kind, command.Name, exceptId: null, cancellationToken))
            return CatalogErrors.DuplicateName;

        var item = db.Add(command.Kind, command.Name);
        await db.SaveChangesAsync(cancellationToken);

        return CatalogItemResponse.From(item);
    }
}

internal static class CatalogValidation
{
    public static IRuleBuilderOptions<T, string> CatalogName<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty()
            .Must(name => CatalogItem.Clean(name).Length is > 0 and <= CatalogItem.NameMaxLength)
            .WithMessage($"Name must be 1 to {CatalogItem.NameMaxLength} characters.");
}
