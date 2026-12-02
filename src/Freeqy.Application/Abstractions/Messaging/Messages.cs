using Freeqy.Domain.Common;

namespace Freeqy.Application.Abstractions.Messaging;

// Every use case is a command (changes state) or a query (reads state) and always returns a Result.
// These wrap Mediator's interfaces so handlers never have to spell out Result<T> twice.

public interface ICommand : Mediator.ICommand<Result>;

public interface ICommand<TResponse> : Mediator.ICommand<Result<TResponse>>;

public interface IQuery<TResponse> : Mediator.IQuery<Result<TResponse>>;

public interface ICommandHandler<in TCommand> : Mediator.ICommandHandler<TCommand, Result>
    where TCommand : ICommand;

public interface ICommandHandler<in TCommand, TResponse> : Mediator.ICommandHandler<TCommand, Result<TResponse>>
    where TCommand : ICommand<TResponse>;

public interface IQueryHandler<in TQuery, TResponse> : Mediator.IQueryHandler<TQuery, Result<TResponse>>
    where TQuery : IQuery<TResponse>;
