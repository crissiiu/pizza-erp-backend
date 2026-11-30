using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using PizzaERP.SharedKernel;

public sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        var (status, title) = exception switch
        {
            UnauthorizedPinException => (401, "Authentication failed"),
            BusinessRuleException => (422, "Business rule violation"),
            DomainException => (400, "Domain error"),
            SqlException => (503, "Database operation failed"),
            _ => (500, "An unexpected error occurred")
        };
        logger.LogError(exception, "Request failed with status {StatusCode}", status);
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = status < 500 ? exception.Message : "The request could not be completed.",
            Instance = context.Request.Path
        }, cancellationToken);
        return true;
    }
}
