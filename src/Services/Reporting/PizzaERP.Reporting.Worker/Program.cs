using Microsoft.Extensions.Hosting;
// Add durable handlers before enabling this worker.
var builder = Host.CreateApplicationBuilder(args);
await builder.Build().RunAsync();
