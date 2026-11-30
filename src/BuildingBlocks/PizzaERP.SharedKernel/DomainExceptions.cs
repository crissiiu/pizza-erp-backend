namespace PizzaERP.SharedKernel;

public class DomainException(string message) : Exception(message);
public sealed class BusinessRuleException(string message) : DomainException(message);
public sealed class UnauthorizedPinException() : DomainException("The employee code or PIN is invalid.");
