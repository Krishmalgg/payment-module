using System.Text.Json;
using System.Text.Json.Nodes;
using PaymentModule.Application.Features.Payments.Commands.AddCard;
using PaymentModule.Application.Features.Payments.Commands.CreatePaymentIntent;
using PaymentModule.Application.Features.Payments.Common;
using PaymentModule.Application.Features.Refunds.Commands.ProcessRefund;
using PaymentModule.Contracts;
using PaymentModule.Contracts.Cards;
using PaymentModule.Contracts.Common;
using PaymentModule.Contracts.Events;
using PaymentModule.Contracts.Payments;
using PaymentModule.Contracts.Refunds;
using Xunit;

namespace PaymentModule.SecurityTests;

/// <summary>
/// The wire contract shared with the SDK. A failure here means the JSON callers see has changed:
/// update these assertions alongside intentional wire changes in the SDK repository.
/// </summary>
public class ContractJsonTests
{
    private static readonly Guid Customer = Guid.Parse("11111111-1111-1111-1111-111111111111");

    // The server reads requests case-insensitively, as the controllers and consumers do.
    private static readonly JsonSerializerOptions Read = new() { PropertyNameCaseInsensitive = true };

    private static JsonObject ToJson<T>(T value) => JsonNode.Parse(JsonSerializer.Serialize(value))!.AsObject();

    private static string[] Keys(JsonObject o) => o.Select(p => p.Key).OrderBy(k => k).ToArray();

    // ── Field names ──────────────────────────────────────────────────────────

    [Fact]
    public void AddCardRequest_WritesCustomerRefAndOmitsUnsetOptionalFields()
    {
        var json = ToJson(new AddCardRequest { CustomerRef = Customer.ToString() });

        Assert.Equal(new[] { "customerRef" }, Keys(json));
    }

    [Fact]
    public void UserData_WritesCamelCaseNames_AndNeverTheDeprecatedOnes()
    {
        var json = ToJson(new UserData
        {
            CustomerRef = "c1",
            Email = "a@b.lk",
            FirstName = "Nimal",
            LastName = "Perera",
            Phone = "0771234567",
            Billing = new BillingAddress { Line1 = "12 Galle Rd", City = "Colombo", Country = "LK" }
        });

        Assert.Equal(
            new[] { "billing", "customerRef", "email", "firstName", "lastName", "paymentMethodId", "phone" },
            Keys(json));
        Assert.Equal(
            new[] { "city", "country", "line1", "line2", "postalCode", "state" },
            Keys(json["billing"]!.AsObject()));
    }

    [Fact]
    public void InitiatePaymentResponse_HasTheCheckoutInstructionShape()
    {
        var json = ToJson(new InitiatePaymentResponse { Action = CheckoutActions.FormPost });

        Assert.Equal(
            new[] { "action", "fields", "orderId", "provider", "status", "transactionId", "url" },
            Keys(json));
        Assert.Equal("form_post", json["action"]!.GetValue<string>());
    }

    [Fact]
    public void RefundRequest_KeepsItsSnakeCaseNames()
    {
        var json = ToJson(new RefundRequest
        {
            RefundId = "r1", OrderId = "o1", TransactionId = "t1", Reason = "x", CustomerRef = "c1", Amount = 10m
        });

        Assert.Equal(
            new[] { "amount", "customer_ref", "order_id", "reason", "refund_id", "transaction_id" },
            Keys(json));
    }

    [Fact]
    public void StoredCardDto_NeverCarriesAToken()
    {
        var keys = Keys(ToJson(new StoredCardDto()));

        Assert.Equal(
            new[] { "brand", "cardExpiry", "cardHolderName", "cardNo", "id", "isDefault", "provider" },
            keys);
        Assert.DoesNotContain(keys, k => k.Contains("token", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PaymentStatusChangedEvent_SendsCustomerRef_AndNoLongerUserId()
    {
        var json = ToJson(new PaymentStatusChangedEvent { CustomerRef = "c1" });

        Assert.Equal("c1", json["customerRef"]!.GetValue<string>());
        Assert.False(json.ContainsKey("userId"));
    }

    // ── New payloads (customerRef) ───────────────────────────────────────────

    [Fact]
    public void AddCard_PayloadWithCustomerRef_IsAccepted()
    {
        var payload = $$"""
            {
              "provider": "payhere",
              "orderId": "CARD_1",
              "customerRef": "{{Customer}}",
              "userData": { "customerRef": "{{Customer}}", "email": "a@b.lk", "firstName": "Nimal", "phone": "0771234567" }
            }
            """;

        var command = AddCardCommand.FromRequest(JsonSerializer.Deserialize<AddCardRequest>(payload, Read)!);

        Assert.Equal(Customer.ToString(), command.CustomerRef);
        Assert.Equal("CARD_1", command.OrderId);
        Assert.Equal("0771234567", command.UserData!.Phone);
    }

    [Fact]
    public void Initiate_PayloadWithCustomerRef_IsAccepted()
    {
        var payload = $$"""
            {
              "provider": "payhere", "orderId": "ORD-1", "amount": 1500.00, "currency": "LKR",
              "idempotencyKey": "body-key",
              "userData": { "customerRef": "{{Customer}}", "email": "a@b.lk", "firstName": "Nimal", "lastName": "Perera" }
            }
            """;

        var request = JsonSerializer.Deserialize<InitiatePaymentRequest>(payload, Read)!;
        var command = CreatePaymentIntentCommand.FromRequest(request);

        Assert.Equal(Customer.ToString(), command.UserData.ResolveCustomerRef());
        Assert.Equal(1500.00m, command.Amount);
        Assert.Equal("body-key", command.IdempotencyKey);
    }

    // ── Old payloads (userId / user_id) are refused ──────────────────────────

    [Fact]
    public void AddCard_OldPayloadWithUserId_IsRefused()
    {
        var payload = $$"""{ "provider": "payhere", "userId": "{{Customer}}", "userData": { "userId": "{{Customer}}" } }""";

        var request = JsonSerializer.Deserialize<AddCardRequest>(payload, Read)!;

        Assert.Throws<ArgumentException>(() => AddCardCommand.FromRequest(request));
    }

    [Fact]
    public void Initiate_OldUserDataUserId_IsNotReadAsTheCustomer()
    {
        var user = JsonSerializer.Deserialize<UserData>($$"""{ "userId": "{{Customer}}" }""", Read)!;

        Assert.Null(user.ResolveCustomerRef());
    }

    [Fact]
    public void Refund_OldPayloadWithUserId_HasNoCustomer()
    {
        // The controller and consumer answer this with "customer_ref is required".
        var payload = """{ "refund_id": "r1", "transaction_id": "t1", "user_id": "c1" }""";

        var command = ProcessRefundCommand.FromRequest(JsonSerializer.Deserialize<RefundRequest>(payload, Read)!);

        Assert.Null(command.CustomerRef);
    }

    [Theory]
    [InlineData(typeof(AddCardRequest))]
    [InlineData(typeof(GetStoredCardsRequest))]
    [InlineData(typeof(UserData))]
    [InlineData(typeof(RefundRequest))]
    [InlineData(typeof(PaymentStatusChangedEvent))]
    [InlineData(typeof(SuspiciousActivityEvent))]
    public void Contracts_HaveNoUserIdField(Type type)
    {
        var names = type.GetProperties()
            .Select(p => p.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonPropertyNameAttribute), false)
                .Cast<System.Text.Json.Serialization.JsonPropertyNameAttribute>().SingleOrDefault()?.Name ?? p.Name);

        Assert.DoesNotContain(names, n => n is "userId" or "user_id");
    }

    [Fact]
    public void Initiate_HeaderIdempotencyKeyWinsOverTheBody()
    {
        var request = new InitiatePaymentRequest { IdempotencyKey = "body-key" };

        Assert.Equal("header-key", CreatePaymentIntentCommand.FromRequest(request, "header-key").IdempotencyKey);
    }

    [Fact]
    public void AddCard_FallsBackToUserDataCustomerRef()
    {
        var request = new AddCardRequest { UserData = new UserData { CustomerRef = Customer.ToString() } };

        Assert.Equal(Customer.ToString(), AddCardCommand.FromRequest(request).CustomerRef);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AddCard_WithoutAUsableCustomer_IsRefused(string? customerRef)
    {
        var request = new AddCardRequest { CustomerRef = customerRef };

        Assert.Throws<ArgumentException>(() => AddCardCommand.FromRequest(request));
    }

    [Fact]
    public void AddCard_CustomerRefLongerThanTheColumn_IsRefused()
    {
        var request = new AddCardRequest { CustomerRef = new string('x', PaymentModule.Domain.Common.CustomerReference.MaxLength + 1) };

        Assert.Throws<ArgumentException>(() => AddCardCommand.FromRequest(request));
    }

    [Theory]
    [InlineData("cust_42")]
    [InlineData("student-0091")]
    [InlineData("11111111-1111-1111-1111-111111111111")]
    public void AddCard_AnyCustomerRefString_IsAccepted(string customerRef)
    {
        var request = new AddCardRequest { CustomerRef = $"  {customerRef} " };

        Assert.Equal(customerRef, AddCardCommand.FromRequest(request).CustomerRef);
    }

    [Fact]
    public void Refund_ReadsCustomerRef()
    {
        var payload = """{ "refund_id": "r1", "transaction_id": "t1", "customer_ref": "c1" }""";

        var command = ProcessRefundCommand.FromRequest(JsonSerializer.Deserialize<RefundRequest>(payload, Read)!);

        Assert.Equal("c1", command.CustomerRef);
    }

    // ── Package rules ────────────────────────────────────────────────────────

    [Fact]
    public void Contracts_DependsOnNothingButTheBaseLibrary()
    {
        var references = typeof(UserData).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToArray();

        Assert.All(references, name =>
            Assert.True(name == "netstandard" || name.StartsWith("System", StringComparison.Ordinal),
                $"PaymentModule.Contracts must not reference {name}."));
    }

    [Fact]
    public void Contracts_TargetsNet8_SoTheNet8MainBackendCanUseIt()
    {
        var framework = typeof(UserData).Assembly
            .GetCustomAttributes(typeof(System.Runtime.Versioning.TargetFrameworkAttribute), false)
            .Cast<System.Runtime.Versioning.TargetFrameworkAttribute>()
            .Single().FrameworkName;

        Assert.Equal(".NETCoreApp,Version=v8.0", framework);
    }
}
