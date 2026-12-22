using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace PaymentModule.Api.Middleware;

/// <summary>
/// Turns caller mistakes thrown by our own code into 400 Bad Request instead of 500:
///   - <see cref="ArgumentException"/> thrown from PaymentModule code
///     (e.g. "Raw card tokens are not accepted", "Provider is required", "Stored card ... was not found")
///   - FluentValidation <see cref="ValidationException"/> from the MediatR ValidationBehavior
///
/// It is an ACTION filter on purpose: the result it sets still runs through result filters, so
/// S2SResponseSigningFilter signs and wraps it like any other response. (An exception filter's
/// result skips result filters and would go out unsigned.) Endpoints without [KeepHttpStatus]
/// therefore keep their usual 200 envelope with isSuccess=false; [KeepHttpStatus] endpoints answer 400.
///
/// ArgumentExceptions thrown by framework or library code are left alone: they are bugs (500),
/// and their messages may describe internals.
/// </summary>
public sealed class BadRequestExceptionFilter : IActionFilter
{
    private readonly ILogger<BadRequestExceptionFilter> _logger;

    public BadRequestExceptionFilter(ILogger<BadRequestExceptionFilter> logger) => _logger = logger;

    public void OnActionExecuting(ActionExecutingContext context) { }

    public void OnActionExecuted(ActionExecutedContext context)
    {
        if (context.Exception is null || context.ExceptionHandled)
            return;

        switch (context.Exception)
        {
            case ValidationException validation:
                var errors = validation.Errors
                    .Select(e => new { field = e.PropertyName, message = e.ErrorMessage })
                    .ToList();
                _logger.LogWarning("Request rejected by validation ({Count} errors) on {Path}",
                    errors.Count, context.HttpContext.Request.Path);
                context.Result = new BadRequestObjectResult(new { error = "Validation failed", errors });
                context.ExceptionHandled = true;
                break;

            case ArgumentException argument when IsThrownByOurCode(argument):
                _logger.LogWarning("Request rejected on {Path}: {Reason}",
                    context.HttpContext.Request.Path, argument.Message);
                context.Result = new BadRequestObjectResult(new { error = argument.Message });
                context.ExceptionHandled = true;
                break;
        }
    }

    public static bool IsThrownByOurCode(Exception ex)
    {
        var assembly = ex.TargetSite?.DeclaringType?.Assembly.GetName().Name;
        return assembly is not null && assembly.StartsWith("PaymentModule.", StringComparison.Ordinal);
    }
}
