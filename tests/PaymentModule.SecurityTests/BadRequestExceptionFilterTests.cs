using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using PaymentModule.Api.Middleware;
using PaymentModule.Domain.Entities;

namespace PaymentModule.SecurityTests;

/// <summary>
/// Caller mistakes must reach the main server as 400 (signed by the result filter), not 500.
/// </summary>
public class BadRequestExceptionFilterTests
{
    private static ActionExecutedContext Run(Exception ex)
    {
        var actionContext = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());
        var context = new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), controller: new object())
        {
            Exception = ex
        };
        new BadRequestExceptionFilter(NullLogger<BadRequestExceptionFilter>.Instance).OnActionExecuted(context);
        return context;
    }

    private static Exception Capture(Action throwing)
    {
        try { throwing(); }
        catch (Exception ex) { return ex; }
        throw new InvalidOperationException("expected an exception");
    }

    [Fact]
    public void ArgumentException_from_our_code_becomes_400_with_its_message()
    {
        // Thrown by PaymentModule.Domain, like the handler's "Raw card tokens are not accepted".
        var ex = Capture(() => new StoredCard(Guid.NewGuid(), Guid.NewGuid().ToString(), "order-1", provider: ""));

        var context = Run(ex);

        Assert.True(context.ExceptionHandled);
        var result = Assert.IsType<BadRequestObjectResult>(context.Result);
        Assert.Equal(400, result.StatusCode);
        var error = result.Value!.GetType().GetProperty("error")!.GetValue(result.Value) as string;
        Assert.Contains("provider", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidationException_becomes_400_listing_each_field()
    {
        var ex = new ValidationException(new[]
        {
            new ValidationFailure("Amount", "Amount must be greater than 0"),
            new ValidationFailure("Currency", "Currency is required"),
        });

        var context = Run(ex);

        Assert.True(context.ExceptionHandled);
        var result = Assert.IsType<BadRequestObjectResult>(context.Result);
        var errors = (System.Collections.IEnumerable)result.Value!.GetType().GetProperty("errors")!.GetValue(result.Value)!;
        Assert.Equal(2, errors.Cast<object>().Count());
    }

    [Fact]
    public void ArgumentException_from_framework_code_stays_unhandled()
    {
        // Thrown inside System.Private.CoreLib, not by PaymentModule code.
        var frameworkArg = Capture(() => ArgumentException.ThrowIfNullOrWhiteSpace(" "));

        var context = Run(frameworkArg);

        Assert.False(context.ExceptionHandled);
        Assert.Null(context.Result);
    }

    [Fact]
    public void Server_faults_stay_unhandled()
    {
        var context = Run(new InvalidOperationException("Two handlers both claim Payment."));

        Assert.False(context.ExceptionHandled);
        Assert.Null(context.Result);
    }
}
