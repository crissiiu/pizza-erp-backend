using System.Net;
using System.Net.Mail;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PizzaERP.Modules.Identity.Infrastructure.Saas;

public sealed class AccountMailSender(IServiceScopeFactory scopes, IConfiguration config, IDataProtectionProvider protection, ILogger<AccountMailSender> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue<bool>("Mail:Enabled")) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<SaasDbContext>(); var now = DateTimeOffset.UtcNow;
                var mail = await db.AccountMails.AsNoTracking().Where(x => x.SentAt == null && (x.LeaseUntil == null || x.LeaseUntil < now)).OrderBy(x => x.CreatedAt).FirstOrDefaultAsync(stoppingToken);
                if (mail is not null && await db.AccountMails.Where(x => x.Id == mail.Id && x.SentAt == null && (x.LeaseUntil == null || x.LeaseUntil < now))
                    .ExecuteUpdateAsync(x => x.SetProperty(m => m.LeaseUntil, now.AddMinutes(2)), stoppingToken) == 1)
                {
                    using var payload = JsonDocument.Parse(protection.CreateProtector("account-mail.v1").Unprotect(mail.ProtectedPayload));
                    var p = payload.RootElement; var tid = p.GetProperty("tenantId");
                    var host = tid.ValueKind == JsonValueKind.Null ? config["Saas:PlatformHost"] : await db.Domains.Where(x => x.TenantId == tid.GetGuid()).Select(x => x.Host).FirstAsync(stoppingToken);
                    var scheme = config["Mail:LinkScheme"] ?? "https";
                    var port = config["Mail:LinkPort"];
                    var origin = $"{scheme}://{host}" + (string.IsNullOrEmpty(port) ? "" : $":{int.Parse(port)}");
                    var path = mail.Purpose == "invitation" ? "/accept-invitation" : "/reset-password";
                    var url = $"{origin}{path}?email={Uri.EscapeDataString(mail.Email)}&token={Uri.EscapeDataString(p.GetProperty("token").GetString()!)}";
                    using var message = new MailMessage(config["Mail:From"] ?? throw new InvalidOperationException("Set Mail:From."), mail.Email, $"PizzaERP {mail.Purpose}", $"Open this link to continue: {url}\nIf you did not request this action, ignore this email.");
                    using var smtp = new SmtpClient(config["Mail:SmtpHost"], config.GetValue("Mail:SmtpPort", 587)) { EnableSsl = true, Timeout = 15000 };
                    if (!string.IsNullOrEmpty(config["Mail:Username"])) smtp.Credentials = new NetworkCredential(config["Mail:Username"], config["Mail:Password"]);
                    await smtp.SendMailAsync(message, stoppingToken);
                    await db.AccountMails.Where(x => x.Id == mail.Id).ExecuteUpdateAsync(x => x.SetProperty(m => m.SentAt, DateTimeOffset.UtcNow).SetProperty(m => m.ProtectedPayload, ""), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch { log.LogWarning("Account email delivery failed; queued payload retained for retry. Check SMTP/DB/key configuration."); }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }
}
