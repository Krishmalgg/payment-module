using PaymentModule.Contracts.Common;

namespace PaymentModule.Application.Features.Payments.Common;

/// <summary>
/// Builds the neutral metadata bag handed to a gateway adapter from the customer's details.
/// Shared by checkout and add card so both send the gateway the same customer fields.
/// Adapters decide how to transmit it (PayHere uses form fields and custom_1/custom_2;
/// Stripe uses its metadata object).
/// </summary>
public static class CustomerMetadata
{
    public static Dictionary<string, string> Build(
        UserData? user,
        string? orderId,
        IReadOnlyDictionary<string, string>? baseMetadata = null)
    {
        var metadata = baseMetadata is not null
            ? new Dictionary<string, string>(baseMetadata)
            : new Dictionary<string, string>();

        void Set(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) metadata[key] = value;
        }

        Set("order_id", orderId);

        if (user is null) return metadata;

        var (firstName, lastName) = user.ResolveName();
        var billing = user.ResolveBilling();

        // Gateway-facing key stays "user_id": adapters echo it back (PayHere custom_1).
        Set("user_id", user.ResolveCustomerRef());
        Set("email", user.Email);
        Set("phone", user.Phone);
        Set("first_name", firstName);
        Set("last_name", lastName);
        Set("address", billing.Line1);
        Set("address_line2", billing.Line2);
        Set("city", billing.City);
        Set("state", billing.State);
        Set("postal_code", billing.PostalCode);
        Set("country", billing.Country);

        return metadata;
    }
}
