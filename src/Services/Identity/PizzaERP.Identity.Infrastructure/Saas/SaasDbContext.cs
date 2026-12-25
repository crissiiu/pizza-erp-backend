using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace PizzaERP.Identity.Infrastructure.Saas;

public sealed record SampleEnvelope(Guid MessageId, Guid TenantId, Guid JobId, string CorrelationId, int SchemaVersion, DateTimeOffset Deadline, string Value, bool Uppercase);

public sealed class SaasUser : IdentityUser<Guid> { public bool IsPlatformAdmin { get; set; } public bool IsActive { get; set; } = true; }
public sealed class Tenant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public string ConnectionName { get; set; } = "PizzaERP";
    public string Plan { get; set; } = "standard";
    public string ThemeJson { get; set; } = "{}";
    public string RulesJson { get; set; } = "{\"sampleUppercase\":true}";
    public string FeaturesJson { get; set; } = "[\"catalog\",\"sample\"]";
    public int ConfigVersion { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
public sealed class TenantDomain { public string Host { get; set; } = ""; public Guid TenantId { get; set; } }
public sealed class Membership
{
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public string Role { get; set; } = "reader";
    public string PermissionsJson { get; set; } = "[]";
    public string StoreIdsJson { get; set; } = "[]";
    public bool AllStores { get; set; }
    public bool IsActive { get; set; } = true;
}
public sealed class UserSession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public Guid? TenantId { get; set; }
    public string SecurityStamp { get; set; } = "";
    public bool MfaVerified { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public bool Revoked { get; set; }
}
public sealed class Invitation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
}
// Delivery adapter can consume this table; tokens never appear in application logs.
public sealed class AccountMail
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Email { get; set; } = "";
    public string Purpose { get; set; } = "";
    public string ProtectedPayload { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
}
public sealed class AuditEntry
{
    public long Id { get; set; }
    public Guid? TenantId { get; set; }
    public string Actor { get; set; } = "";
    public string Action { get; set; } = "";
    public string Detail { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
public sealed class SampleJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid ActorId { get; set; }
    public string IdempotencyKey { get; set; } = "";
    public string Value { get; set; } = "";
    public string State { get; set; } = "Pending";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }
    public string? Result { get; set; }
}
public sealed class SampleExecution { public Guid JobId { get; set; } public Guid TenantId { get; set; } public string Result { get; set; } = ""; }
public sealed class OutboxMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public string Type { get; set; } = "SampleJobRequested.v1";
    public string Payload { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public int Attempts { get; set; }
}
public sealed class InboxMessage { public Guid MessageId { get; set; } public Guid TenantId { get; set; } public DateTimeOffset ReceivedAt { get; set; } = DateTimeOffset.UtcNow; }

public sealed class SaasDbContext(DbContextOptions<SaasDbContext> options) : IdentityDbContext<SaasUser, IdentityRole<Guid>, Guid>(options)
{
    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<TenantDomain> Domains => Set<TenantDomain>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<UserSession> Sessions => Set<UserSession>();
    public DbSet<Invitation> Invitations => Set<Invitation>();
    public DbSet<AccountMail> AccountMails => Set<AccountMail>();
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();
    public DbSet<SampleJob> SampleJobs => Set<SampleJob>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();
    public DbSet<InboxMessage> Inbox => Set<InboxMessage>();
    public DbSet<SampleExecution> Executions => Set<SampleExecution>();
    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.HasDefaultSchema("Saas");
        b.Entity<Tenant>().HasIndex(x => x.Slug).IsUnique();
        b.Entity<Tenant>().Property(x => x.Slug).HasMaxLength(63);
        b.Entity<Tenant>().Property(x => x.ConfigVersion).IsConcurrencyToken();
        b.Entity<TenantDomain>().HasKey(x => x.Host);
        b.Entity<TenantDomain>().Property(x => x.Host).HasMaxLength(253);
        b.Entity<TenantDomain>().HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Membership>().HasKey(x => new { x.TenantId, x.UserId });
        b.Entity<Membership>().HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Membership>().HasOne<SaasUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Invitation>().Property(x => x.TokenHash).HasMaxLength(64);
        b.Entity<Invitation>().HasIndex(x => x.TokenHash).IsUnique();
        b.Entity<SampleJob>().Property(x => x.IdempotencyKey).HasMaxLength(100);
        b.Entity<SampleJob>().HasIndex(x => new { x.TenantId, x.ActorId, x.IdempotencyKey }).IsUnique();
        b.Entity<InboxMessage>().HasKey(x => new { x.TenantId, x.MessageId });
        b.Entity<SampleExecution>().HasKey(x => new { x.TenantId, x.JobId });
        b.Entity<OutboxMessage>().HasIndex(x => new { x.SentAt, x.LeaseUntil });
    }
}

