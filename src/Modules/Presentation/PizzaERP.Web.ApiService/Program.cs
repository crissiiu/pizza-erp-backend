using PizzaERP.Infrastructure.Shared;
using PizzaERP.Modules.Catalog.Application;
using PizzaERP.Modules.Catalog.Infrastructure;
using PizzaERP.Modules.Identity.Infrastructure;
using PizzaERP.Modules.Inventory.Infrastructure;
using PizzaERP.Modules.Sales.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddProblemDetails();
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
        policy.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod();
    }
}));

var app = builder.Build();

app.UseExceptionHandler();
app.UseCors("ConfiguredOrigins");
app.MapGet("/", () => Results.Ok(new { service = "PizzaERP API", status = "ready" }));
app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
app.MapGet("/api/catalog/products", async (ICatalogQueryService catalog, bool? activeOnly, CancellationToken cancellationToken) =>
    Results.Ok(await catalog.GetProductsAsync(activeOnly ?? true, cancellationToken)));

app.Run();


