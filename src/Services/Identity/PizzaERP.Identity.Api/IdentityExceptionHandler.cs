using Microsoft.AspNetCore.Diagnostics;
using PizzaERP.Identity.Infrastructure.Saas;

namespace PizzaERP.Identity.Api;

public sealed class IdentityExceptionHandler(ILogger<IdentityExceptionHandler> log) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception error, CancellationToken token)
    {
        var (status, code, detail) = error switch
        {
            SaasApiException e => (e.Status, e.Code, e.Message),
            System.ComponentModel.DataAnnotations.ValidationException => (400, "invalid_input", "Invalid input."),
            Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException => (409, "concurrent_update", "Reload before saving."),
            _ => (500, "internal_error", "Request failed.")
        };
        if (status == 500) log.LogError(error, "Identity request failed");
        context.Response.StatusCode = status;
        await Results.Problem(statusCode: status, title: code, detail: detail).ExecuteAsync(context);
        return true;
    }
}
