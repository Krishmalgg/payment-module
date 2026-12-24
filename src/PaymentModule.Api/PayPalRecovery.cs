using Microsoft.EntityFrameworkCore;
using PaymentModule.Application.Features.Payments.Webhooks;
using PaymentModule.Domain.Entities;
using PaymentModule.Domain.Ports;
using PaymentModule.Infrastructure.Gateways.Adapters;
using PaymentModule.Infrastructure.Persistence.DbContext;

namespace PaymentModule.Api;

public sealed class PayPalRecovery(IServiceScopeFactory scopes, IPaymentGatewayResolver gateways,
    ILogger<PayPalRecovery> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var paypal = (PayPalAdapter)gateways.Resolve("paypal");
        var pollAt = DateTime.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<SecureDbContext>();
                var now = DateTime.UtcNow;
                var receipts = db.Set<PayPalReceipt>();
                var due = await receipts.AsNoTracking().Where(r => r.NextAttempt <= now)
                    .OrderBy(r => r.NextAttempt).Take(50).ToListAsync(ct);
                foreach (var receipt in due)
                {
                    var claim = receipts.Where(r => r.Id == receipt.Id && r.Attempts == receipt.Attempts && r.NextAttempt <= now);
                    var retry = now.AddMinutes(Math.Min(60, 2 + receipt.Attempts * 2));
                    if (await claim.ExecuteUpdateAsync(s => s.SetProperty(r => r.NextAttempt, retry)
                        .SetProperty(r => r.Attempts, r => r.Attempts + 1), ct) == 0) continue;
                    if (await Apply(paypal, receipt, ct))
                        await receipts.Where(r => r.Id == receipt.Id).ExecuteUpdateAsync(
                            s => s.SetProperty(r => r.NextAttempt, (DateTime?)null), ct);
                }
                if (now < pollAt) continue;
                pollAt = now.AddMinutes(5);
                var pending = await db.Set<Refund>().AsNoTracking()
                    .Where(r => r.Status == RefundStatus.Processing && r.ProviderRefundRef != null
                        && db.Set<Transaction>().Any(t => t.Id.ToString() == r.TransactionId && t.Provider == "PAYPAL"))
                    .Select(r => r.ProviderRefundRef).ToListAsync(ct);
                foreach (var reference in pending)
                    await Apply(paypal, new PayPalReceipt { ResourceId = reference!, Kind = "PAYMENT.REFUND.PENDING" }, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "PayPal recovery cycle failed");
            }
        }
    }

    private async Task<bool> Apply(PayPalAdapter paypal, PayPalReceipt receipt, CancellationToken ct)
    {
        try
        {
            var result = await paypal.ReadReceipt(receipt, ct);
            using var scope = scopes.CreateScope();
            var handler = scope.ServiceProvider.GetServices<IWebhookEventHandler>()
                .SingleOrDefault(h => h.EventType == result.EventType);
            if (handler != null) await handler.HandleAsync(result, paypal.Provider, ct);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Retrying PayPal resource {Reference}", receipt.ResourceId);
            return false;
        }
    }
}
