using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PaymentModule.Api.Security;

namespace PaymentModule.SecurityTests;

public class NonceCleanupTests
{
    private const string ApiKey = "test-api-key";
    private const string Secret = "test-signing-secret";
    private const string Path = "/api/v1/payments/initiate";
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private readonly HmacSigner _signer = new(NullLogger<HmacSigner>.Instance);

    [Fact]
    public void Cleanup_keeps_nonces_through_the_inclusive_timestamp_window()
    {
        var clock = new ManualClock(Start);
        var validator = CreateValidator(clock);
        var olderTimestamp = Start.AddSeconds(-10);
        var newerTimestamp = Start.AddSeconds(15);

        Assert.True(Validate(validator, "older", olderTimestamp).IsValid);
        Assert.True(Validate(validator, "newer", newerTimestamp).IsValid);

        clock.Now = Start.AddSeconds(20);
        validator.CleanupExpiredNonces();
        Assert.Equal(2, validator.ActiveNonceCount);
        Assert.StartsWith("Duplicate nonce", Validate(validator, "older", olderTimestamp).Reason);

        clock.Now = Start.AddSeconds(21);
        validator.CleanupExpiredNonces();
        Assert.Equal(1, validator.ActiveNonceCount);
        Assert.Equal("Request timestamp expired", Validate(validator, "older", olderTimestamp).Reason);
        Assert.StartsWith("Duplicate nonce", Validate(validator, "newer", newerTimestamp).Reason);

        clock.Now = Start.AddSeconds(46);
        validator.CleanupExpiredNonces();
        Assert.Equal(0, validator.ActiveNonceCount);
    }

    [Fact]
    public async Task Concurrent_requests_can_register_a_nonce_only_once()
    {
        var validator = CreateValidator(new ManualClock(Start));
        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => Validate(validator, "one-request", Start))));

        Assert.Single(results.Where(result => result.IsValid));
        Assert.Equal(1, validator.ActiveNonceCount);
    }

    [Fact]
    public void A_request_that_expires_during_validation_is_rejected()
    {
        var validator = CreateValidator(new AdvancingClock());
        var result = Validate(validator, "expires-during-validation", Start.AddSeconds(-30));

        Assert.False(result.IsValid);
        Assert.Equal("Request timestamp expired", result.Reason);
    }

    private SecurityHeaderValidator CreateValidator(TimeProvider clock) =>
        new(_signer, Options.Create(new S2SSecurityOptions { ApiKeys = [ApiKey], HmacSecrets = [Secret] }),
            NullLogger<SecurityHeaderValidator>.Instance, clock);

    private ValidationResult Validate(SecurityHeaderValidator validator, string nonce, DateTimeOffset signedAt)
    {
        var timestamp = signedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signature = _signer.GenerateSignature("POST", Path, "{}", nonce, timestamp, Secret);
        return validator.Validate("{}", ApiKey, nonce, timestamp, signature, "POST", Path);
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class AdvancingClock : TimeProvider
    {
        private int _reads;
        public override DateTimeOffset GetUtcNow() => Start.AddSeconds(_reads++);
    }
}
