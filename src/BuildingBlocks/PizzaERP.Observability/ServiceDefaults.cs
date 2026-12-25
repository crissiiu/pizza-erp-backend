using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
namespace PizzaERP.Observability;
public static class ServiceDefaults
{
 public static T AddPizzaTelemetry<T>(this T builder,string serviceName) where T:IHostApplicationBuilder
 {
  builder.Logging.AddJsonConsole(options=>options.IncludeScopes=true);
  var endpoint=builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
  builder.Services.AddOpenTelemetry().ConfigureResource(r=>r.AddService(serviceName))
   .WithTracing(t=>{t.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddSource("PizzaERP.Messaging");if(!string.IsNullOrWhiteSpace(endpoint))t.AddOtlpExporter();})
   .WithMetrics(m=>{m.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddRuntimeInstrumentation().AddMeter("PizzaERP.Messaging");if(!string.IsNullOrWhiteSpace(endpoint))m.AddOtlpExporter();});
  builder.Logging.AddOpenTelemetry(l=>{l.IncludeScopes=true;if(!string.IsNullOrWhiteSpace(endpoint))l.AddOtlpExporter();});
  return builder;
 }
}
