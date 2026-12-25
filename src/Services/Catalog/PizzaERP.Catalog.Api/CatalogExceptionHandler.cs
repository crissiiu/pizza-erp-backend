using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Data.SqlClient;
using PizzaERP.Catalog.Infrastructure;

public sealed class CatalogExceptionHandler(ILogger<CatalogExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception error, CancellationToken token)
    {
        var code = error switch
        {
            System.ComponentModel.DataAnnotations.ValidationException or BadHttpRequestException => NotificationCode.InvalidInput,
            CatalogPreconditionException => NotificationCode.PreconditionRequired,
            InvalidProductCursorException => NotificationCode.InvalidCursor,
            SqlException sql => ApiNotifications.FromSqlNumber(sql.Number),
            _ => NotificationCode.InternalError
        };
        logger.LogError(error, "Catalog request failed with notification {Code}", (int)code);
        var problem = ApiNotifications.Problem(code, context);
        context.Response.StatusCode = problem.Status!.Value;
        await context.Response.WriteAsJsonAsync(problem, options: (System.Text.Json.JsonSerializerOptions?)null, contentType: "application/problem+json", cancellationToken: token);
        return true;
    }
}
