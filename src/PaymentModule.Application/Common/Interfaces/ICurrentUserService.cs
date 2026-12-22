namespace PaymentModule.Application.Common.Interfaces;

public interface ICurrentUserService
{
    /// <summary>The signed-in customer's customerRef, when the request carries one (claim NameIdentifier).</summary>
    string? CustomerRef { get; }
}
