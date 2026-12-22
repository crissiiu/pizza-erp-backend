using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using PizzaERP.Modules.Catalog.Infrastructure;
using PizzaERP.SharedKernel;

public sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is PizzaERP.Modules.Identity.Infrastructure.Saas.SaasApiException saas)
        {
            context.Response.StatusCode = saas.Status;
            await Results.Problem(statusCode: saas.Status, title: saas.Code, detail: saas.Message,
                extensions: new Dictionary<string, object?> { ["errorCode"] = saas.Code, ["traceId"] = context.TraceIdentifier }).ExecuteAsync(context);
            return true;
        }
        if (exception is Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException)
        {
            context.Response.StatusCode = 409;
            await Results.Problem(statusCode: 409, title: "concurrent_update", detail: "Reload before saving.").ExecuteAsync(context);
            return true;
        }
        var code = exception switch
        {
            Microsoft.EntityFrameworkCore.DbUpdateException { InnerException: SqlException sql } => ApiNotifications.FromSqlNumber(sql.Number),
            System.ComponentModel.DataAnnotations.ValidationException or BadHttpRequestException => NotificationCode.InvalidInput,
            CatalogPreconditionException => NotificationCode.PreconditionRequired,
            InvalidProductCursorException => NotificationCode.InvalidCursor,
            UnauthorizedPinException => NotificationCode.Unauthorized,
            BusinessRuleException => NotificationCode.BusinessRule,
            DomainException => NotificationCode.InvalidInput,
            SqlException sql => ApiNotifications.FromSqlNumber(sql.Number),
            _ => NotificationCode.InternalError
        };

        logger.LogError(exception, "Request failed with notification {NotificationCode}", (int)code);
        var problem = ApiNotifications.Problem(code, context);
        context.Response.StatusCode = problem.Status!.Value;
        await context.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json", cancellationToken: cancellationToken);
        return true;
    }
}
