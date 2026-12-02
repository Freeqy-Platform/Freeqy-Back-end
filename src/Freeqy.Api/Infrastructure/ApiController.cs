using Freeqy.Domain.Common;
using Microsoft.AspNetCore.Mvc;

namespace Freeqy.Api.Infrastructure;

/// <summary>
/// Base for all controllers: turns a failed <see cref="Result"/> into an RFC 9457 ProblemDetails response.
/// </summary>
[ApiController]
[Produces("application/json")]
public abstract class ApiController : ControllerBase
{
    protected IActionResult Problem(Error error)
    {
        var status = error.Type switch
        {
            ErrorType.Validation => StatusCodes.Status400BadRequest,
            ErrorType.NotFound => StatusCodes.Status404NotFound,
            ErrorType.Conflict => StatusCodes.Status409Conflict,
            ErrorType.Unauthorized => StatusCodes.Status401Unauthorized,
            ErrorType.Forbidden => StatusCodes.Status403Forbidden,
            _ => StatusCodes.Status500InternalServerError
        };

        var problem = ProblemDetailsFactory.CreateProblemDetails(
            HttpContext,
            statusCode: status,
            title: error.Code,
            detail: error.Description);

        problem.Extensions["code"] = error.Code;
        if (error is ValidationError validation)
            problem.Extensions["errors"] = validation.Errors;

        return new ObjectResult(problem) { StatusCode = status };
    }

    protected IActionResult Match(Result result, Func<IActionResult> onSuccess) =>
        result.IsSuccess ? onSuccess() : Problem(result.Error);

    protected IActionResult Match<T>(Result<T> result, Func<T, IActionResult> onSuccess) =>
        result.IsSuccess ? onSuccess(result.Value) : Problem(result.Error);
}
