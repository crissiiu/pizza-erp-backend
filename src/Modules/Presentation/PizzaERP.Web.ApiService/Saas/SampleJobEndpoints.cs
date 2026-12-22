using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static PizzaERP.Web.ApiService.Saas.AuthEndpoints;
using PizzaERP.Modules.Identity.Infrastructure.Saas;

namespace PizzaERP.Web.ApiService.Saas;

public sealed record SampleInput(string Value);
public static class SampleJobEndpoints
{
    public static IEndpointRouteBuilder MapSampleJobEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var env = endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>();
        var config = endpoints.ServiceProvider.GetRequiredService<IConfiguration>();
        if (!env.IsDevelopment() || !config.GetValue<bool>("Saas:EnableSample")) return endpoints;
        var group = endpoints.MapGroup("/api/dev/sample-jobs");
        group.MapPost("/", async (SampleInput input, HttpContext http, ResolvedTenant resolved, SaasDbContext db) =>
        {
            Check(input.Value is { Length: > 0 and <= 500 }, 400, "invalid_sample", "Value must contain 1–500 characters.");
            var key = http.Request.Headers["Idempotency-Key"].ToString();
            Check(key.Length is > 0 and <= 100, 400, "idempotency_key_required", "Send Idempotency-Key (1–100 characters).");
            var tid = resolved.Tenant!.Id; var uid = UserId(http);
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var existing = await db.SampleJobs.SingleOrDefaultAsync(x => x.TenantId == tid && x.ActorId == uid && x.IdempotencyKey == key);
            if (existing is not null)
            {
                Check(existing.Value == input.Value, 409, "idempotency_conflict", "Key was used with another payload.");
                await tx.CommitAsync(); http.Response.Headers.Location = $"/api/dev/sample-jobs/{existing.Id}"; return Data(existing, 202);
            }
            Check(await db.SampleJobs.CountAsync(x => x.TenantId == tid && x.State == "Pending") < 1000, 429, "sample_backlog_limit", "Tenant sample backlog is full.");
            var job = new SampleJob { TenantId = tid, ActorId = uid, IdempotencyKey = key, Value = input.Value };
            using var rules = JsonDocument.Parse(resolved.Tenant.RulesJson);
            var uppercase = rules.RootElement.TryGetProperty("sampleUppercase", out var v) && v.GetBoolean();
            var message = new SampleEnvelope(Guid.NewGuid(), tid, job.Id, http.TraceIdentifier, 1, DateTimeOffset.UtcNow.AddDays(1), input.Value, uppercase);
            db.SampleJobs.Add(job); db.Outbox.Add(new OutboxMessage { Id = message.MessageId, TenantId = tid, Payload = JsonSerializer.Serialize(message) });
            await db.SaveChangesAsync(); await tx.CommitAsync();
            http.Response.Headers.Location = $"/api/dev/sample-jobs/{job.Id}"; return Data(job, 202);
        }).RequireAuthorization("sample.write");
        group.MapGet("/{id:guid}", async (Guid id, HttpContext http, ResolvedTenant resolved, SaasDbContext db) =>
        {
            var uid = UserId(http); var tid = resolved.Tenant!.Id;
            return Data(await db.SampleJobs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.TenantId == tid && x.ActorId == uid)
                ?? throw new SaasApiException(404, "job_not_found", "Job not found."));
        }).RequireAuthorization("sample.read");
        return endpoints;
    }
}
