using PizzaERP.Infrastructure.Shared;
using PizzaERP.Modules.Catalog.Infrastructure;
using PizzaERP.Modules.Identity.Infrastructure;
using PizzaERP.Modules.Inventory.Infrastructure;
using PizzaERP.Modules.Sales.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddProblemDetails();
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddPizzaErpSqlServer();
builder.Services.AddIdentityModule(builder.Configuration);
builder.Services.AddCatalogModule(builder.Configuration);
builder.Services.AddSalesModule(builder.Configuration);
builder.Services.AddInventoryModule(builder.Configuration);
builder.Services.AddCors(options => options.AddPolicy("ConfiguredOrigins", policy =>
{
    var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
    if (allowedOrigins.Length > 0)
    {
        policy.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("ETag", "Location");
    }
}));

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages(async statusContext =>
{
    var context = statusContext.HttpContext;
    var code = ApiNotifications.FromStatus(context.Response.StatusCode);
    var problem = ApiNotifications.Problem(code, context);
    problem.Status = context.Response.StatusCode;
    await context.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json", cancellationToken: context.RequestAborted);
});
app.UseCors("ConfiguredOrigins");
app.MapGet("/", () => Results.Ok(new { service = "PizzaERP API", status = "ready" }));
app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
app.MapCatalogProductEndpoints();
app.MapCatalogManagementEndpoints();

app.Run();
