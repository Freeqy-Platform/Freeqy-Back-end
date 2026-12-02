using Freeqy.Domain.Common;
using Mediator;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Behaviors;

/// <summary>
/// Logs each use case and its failures. Never logs the message body, which can hold passwords or tokens.
/// </summary>
public sealed class LoggingBehavior<TMessage, TResponse>(ILogger<LoggingBehavior<TMessage, TResponse>> logger)
    : IPipelineBehavior<TMessage, TResponse>
    where TMessage : notnull, IMessage
    where TResponse : Result
{
    public async ValueTask<TResponse> Handle(
        TMessage message,
        MessageHandlerDelegate<TMessage, TResponse> next,
        CancellationToken cancellationToken)
    {
        var name = typeof(TMessage).Name;
        logger.LogDebug("Handling {Message}", name);

        var response = await next(message, cancellationToken);

        if (response.IsFailure)
            logger.LogInformation("{Message} failed: {ErrorCode}", name, response.Error.Code);

        return response;
    }
}
