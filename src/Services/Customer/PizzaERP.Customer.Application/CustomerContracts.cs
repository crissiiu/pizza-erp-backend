namespace PizzaERP.Customer.Application;

public sealed record CustomerActor(Guid TenantId, Guid ActorId);
public sealed record CustomerInput(string Name, string? Phone, string? Email, long ExpectedVersion = 0);
public sealed record CustomerCreate(Guid CommandId, CustomerInput Profile);
public sealed record CustomerView(Guid Id, Guid? AccountId, string Name, string? Phone, string? Email, long Version, bool Anonymized, long Balance);
public sealed record LoyaltyEntry(Guid Id, string Kind, long Points, Guid ReferenceId, int? RuleVersion, Guid? ActorId, string? Reason, DateTimeOffset AtUtc);
public sealed record LoyaltyCommand(Guid CommandId, long Points, string Reason);
public sealed record LoyaltyRuleInput(int ExpectedVersion, long VndPerPoint, long MaximumPointsPerOrder);
public sealed record LoyaltyRule(int Version, long VndPerPoint, long MaximumPointsPerOrder);
public sealed record CustomerSettings(bool LoyaltyEnabled = false);
public sealed class CustomerFault(int status, string code) : Exception(code) { public int Status { get; } = status; }
