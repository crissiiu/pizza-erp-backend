using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using PizzaERP.Modules.Catalog.Infrastructure;
using PizzaERP.SharedKernel;

public sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        var (status, title, errorCode) = exception switch
        {
            InvalidProductCursorException => (400, "InvalidCursor", (int?)50004),
            UnauthorizedPinException => (401, "Authentication failed", (int?)null),
            BusinessRuleException => (422, "Business rule violation", (int?)null),
            DomainException => (400, "Domain error", (int?)null),
            SqlException { Number: 50001 } => (400, "InvalidPage", (int?)50001),
            SqlException { Number: 50002 } => (400, "InvalidPageSize", (int?)50002),
            SqlException { Number: 50003 } => (400, "InvalidLimit", (int?)50003),
            SqlException { Number: 50004 } => (400, "InvalidCursor", (int?)50004),
            SqlException => (503, "Database operation failed", (int?)null),
            _ => (500, "An unexpected error occurred", (int?)null)
        };

        logger.LogError(exception, "Request failed with status {StatusCode}", status);
        context.Response.StatusCode = status;
        var problem = new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = status < 500 ? exception.Message : "The request could not be completed.",
            Instance = context.Request.Path
        };
        if (errorCode.HasValue)
            problem.Extensions["errorCode"] = errorCode.Value;

        await context.Response.WriteAsJsonAsync(problem, cancellationToken);
        return true;
    }
}