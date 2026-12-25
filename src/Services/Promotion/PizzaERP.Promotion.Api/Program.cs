var builder = WebApplication.CreateBuilder(args);
builder.Services.AddProblemDetails();
var app = builder.Build();
app.UseExceptionHandler();
app.MapGet("/health/live", () => Results.Ok(new { service = "Promotion", status = "live" }));
// Not ready for business traffic until this bounded context is implemented.
app.MapGet("/health/ready", () => Results.StatusCode(503));
app.Run();
