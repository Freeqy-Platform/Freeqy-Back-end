using System.Collections.Concurrent;
using System.Reflection;
using FluentValidation;
using Freeqy.Domain.Common;
using Mediator;

namespace Freeqy.Application.Behaviors;

/// <summary>
/// Runs every FluentValidation validator for the message before its handler.
/// On failure it short-circuits with a <see cref="ValidationError"/> holding all field errors.
/// </summary>
public sealed class ValidationBehavior<TMessage, TResponse>(IEnumerable<IValidator<TMessage>> validators)
    : IPipelineBehavior<TMessage, TResponse>
    where TMessage : notnull, IMessage
    where TResponse : Result
{
    public async ValueTask<TResponse> Handle(
        TMessage message,
        MessageHandlerDelegate<TMessage, TResponse> next,
        CancellationToken cancellationToken)
    {
        if (!validators.Any())
            return await next(message, cancellationToken);

        var context = new ValidationContext<TMessage>(message);
        var results = await Task.WhenAll(validators.Select(v => v.ValidateAsync(context, cancellationToken)));

        var errors = results
            .SelectMany(r => r.Errors)
            .Where(f => f is not null)
            .GroupBy(f => f.PropertyName, f => f.ErrorMessage)
            .ToDictionary(g => g.Key, g => g.Distinct().ToArray());

        if (errors.Count == 0)
            return await next(message, cancellationToken);

        return ResultFactory<TResponse>.Failure(new ValidationError(errors));
    }
}

/// <summary>
/// Builds a failed Result or Result&lt;T&gt; when only the closed TResponse type is known.
/// </summary>
internal static class ResultFactory<TResponse> where TResponse : Result
{
    private static readonly ConcurrentDictionary<Type, MethodInfo> Cache = new();

    public static TResponse Failure(Error error)
    {
        if (typeof(TResponse) == typeof(Result))
            return (TResponse)Result.Failure(error);

        var valueType = typeof(TResponse).GetGenericArguments()[0];
        var method = Cache.GetOrAdd(valueType, t =>
            typeof(Result).GetMethod(nameof(Result.Failure), 1, [typeof(Error)])!.MakeGenericMethod(t));

        return (TResponse)method.Invoke(null, [error])!;
    }
}
