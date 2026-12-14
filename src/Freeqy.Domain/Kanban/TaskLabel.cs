using System.Text.RegularExpressions;
using Freeqy.Domain.Common;

namespace Freeqy.Domain.Kanban;

/// <summary>The project's labels were added, renamed or deleted.</summary>
public sealed record TaskLabelsChanged(Guid ProjectId, Guid ChangedById) : IDomainEvent;

/// <summary>A project's label (name + color). Project managers create, edit and delete them; names are unique per project.</summary>
public sealed partial class TaskLabel : Entity
{
    public const int NameMaxLength = 30;

    /// <summary>Per project. Checked by the handler, which counts them.</summary>
    public const int MaxPerProject = 30;

    private TaskLabel() { }

    public Guid ProjectId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string NormalizedName { get; private set; } = string.Empty;

    /// <summary>#RRGGBB, upper case.</summary>
    public string Color { get; private set; } = string.Empty;

    public static Result<TaskLabel> Create(BoardScope scope, Guid actorId, string name, string color)
    {
        if (Guard(scope, actorId) is { } denied)
            return denied;

        var label = new TaskLabel { ProjectId = scope.ProjectId };
        label.Set(name, color);
        label.Raise(new TaskLabelsChanged(scope.ProjectId, actorId));
        return label;
    }

    public Result Update(BoardScope scope, Guid actorId, string name, string color)
    {
        if (Guard(scope, actorId) is { } denied)
            return denied;

        Set(name, color);
        Raise(new TaskLabelsChanged(ProjectId, actorId));
        return Result.Success();
    }

    public Result Delete(BoardScope scope, Guid actorId)
    {
        if (Guard(scope, actorId) is { } denied)
            return denied;

        Raise(new TaskLabelsChanged(ProjectId, actorId));
        return Result.Success();
    }

    public static string Normalize(string name) => name.Trim().ToUpperInvariant();

    public static bool IsColor(string? color) => color is not null && ColorPattern().IsMatch(color.Trim());

    private static Error? Guard(BoardScope scope, Guid actorId) =>
        !scope.IsMember(actorId) ? TaskErrors.NotAllowed
        : !scope.CanManage(actorId) ? TaskLabelErrors.NotAllowed
        : scope.IsReadOnly ? TaskErrors.BoardReadOnly
        : null;

    private void Set(string name, string color)
    {
        Name = name.Trim();
        NormalizedName = Normalize(name);
        Color = color.Trim().ToUpperInvariant();
    }

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex ColorPattern();
}

public static class TaskLabelErrors
{
    public static readonly Error NotFound = Error.NotFound("TaskLabel.NotFound", "Label not found.");
    public static readonly Error NotAllowed = Error.Forbidden("TaskLabel.NotAllowed", "Only project managers can manage labels.");
    public static readonly Error DuplicateName = Error.Conflict("TaskLabel.DuplicateName", "The project already has a label with this name.");
    public static readonly Error TooMany = Error.Conflict("TaskLabel.TooMany", $"A project can have at most {TaskLabel.MaxPerProject} labels.");
}
