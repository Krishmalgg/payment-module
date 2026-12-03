using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PaymentModule.Application.Common.Configuration;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Features.Payments.Webhooks;
using PaymentModule.Domain.Entities;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Exceptions;
using PaymentModule.Domain.Ports;

namespace PaymentModule.Application.Features.Payments.Reconciliation;

/// <summary>
/// One sweep: find old PENDING transactions, ask their provider what happened, apply
/// the answer through the SAME handler a webhook uses.
///
/// THE RULE THIS CLASS EXISTS TO ENFORCE:
/// never change a payment's state because time passed — only because the provider
/// said so. Marking a payment cancelled locally does not cancel it at the provider;
/// it just replaces "honestly unknown" with "confidently wrong". Age may therefore
/// only trigger two things: ask again, or escalate to a human.
///
/// The single exception is a provider that reports NO RECORD of the order. That
/// means no money moved, so the order can be closed safely once it is old enough.
/// </summary>
public class ReconciliationService : IReconciliationService
{
    private readonly IApplicationDbContext _dbContext;
    private readonly IPaymentGatewayResolver _gateways;
    private readonly IWebhookEventHandler _paymentHandler;
    private readonly ReconciliationOptions _options;
    private readonly ILogger<ReconciliationService> _logger;

    public ReconciliationService(
        IApplicationDbContext dbContext,
        IPaymentGatewayResolver gateways,
        IEnumerable<IWebhookEventHandler> handlers,
        IOptions<ReconciliationOptions> options,
        ILogger<ReconciliationService> logger)
    {
        _dbContext = dbContext;
        _gateways = gateways;
        _options = options.Value;
        _logger = logger;

        // Reuse the webhook handler rather than reimplementing status transitions —
        // that inherits its idempotency, terminal-state guards and domain events, so a
        // reconciled payment notifies the customer exactly as a webhook would.
        _paymentHandler = handlers.FirstOrDefault(h => h.EventType == WebhookEventType.Payment)
            ?? throw new InvalidOperationException(
                "No IWebhookEventHandler registered for Payment; reconciliation cannot apply results.");
    }

    public async Task<ReconciliationSummary> ReconcileAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var cutoff = now - TimeSpan.FromMinutes(_options.MinAgeMinutes);

        var stuck = await _dbContext.Transactions
            .IgnoreQueryFilters()
            .Where(t => t.Status == "PENDING" && t.CreatedAt < cutoff)
            .OrderBy(t => t.CreatedAt)
            .Take(_options.BatchSize)
            .ToListAsync(ct);

        if (stuck.Count == 0) return ReconciliationSummary.Empty;

        _logger.LogInformation("Reconciliation: {Count} transaction(s) pending longer than {Min} min.",
            stuck.Count, _options.MinAgeMinutes);

        int settled = 0, stillPending = 0, abandoned = 0, queryFailed = 0, needsAttention = 0;

        foreach (var transaction in stuck)
        {
            if (ct.IsCancellationRequested) break;

            var age = now - transaction.CreatedAt;

            IPaymentGateway gateway;
            try
            {
                gateway = _gateways.Resolve(transaction.Provider);
            }
            catch (UnknownProviderException ex)
            {
                // Historic data from a provider no longer deployed. A human must decide.
                _logger.LogError(ex, "Reconciliation: order {OrderId} uses unregistered provider {Provider}.",
                    transaction.OrderId, transaction.Provider);
                needsAttention++;
                continue;
            }

            var result = await gateway.GetTransactionStatus(transaction.OrderId, ct);

            // --- The query itself failed: status is unknown. Change nothing. ---
            if (result.ErrorMessage is not null)
            {
                _logger.LogWarning("Reconciliation: query failed for {OrderId}: {Error}. Will retry.",
                    transaction.OrderId, result.ErrorMessage);
                queryFailed++;
                continue;
            }

            // --- Provider has no record: no money moved. Safe to close once old enough. ---
            if (!result.Found)
            {
                if (age >= TimeSpan.FromMinutes(_options.AbandonAfterMinutes))
                {
                    _logger.LogInformation(
                        "Reconciliation: {Provider} has no record of {OrderId} after {Age}. " +
                        "Customer never completed checkout — closing as failed.",
                        gateway.Provider, transaction.OrderId, Format(age));

                    transaction.MarkAsFailed();
                    await _dbContext.SaveChangesAsync(ct);
                    abandoned++;
                }
                else
                {
                    stillPending++;
                }
                continue;
            }

            // --- Provider gave a definite answer: apply it through the webhook handler. ---
            if (result.IsTerminal)
            {
                _logger.LogInformation(
                    "Reconciliation: {Provider} reports {Status} for {OrderId} (raw={Raw}) after {Age}. Applying.",
                    gateway.Provider, result.Status, transaction.OrderId, result.RawStatus, Format(age));

                await _paymentHandler.HandleAsync(result.ToWebhookResult(), gateway.Provider, ct);
                settled++;

                WarnOnAmountMismatch(transaction, result);
                continue;
            }

            // --- Provider still says pending. Never guess; escalate if it has been too long. ---
            if (age >= TimeSpan.FromHours(_options.AlertAfterHours))
            {
                _logger.LogCritical(
                    "Reconciliation: order {OrderId} has been PENDING at {Provider} for {Age} " +
                    "({Amount} {Currency}). Manual investigation required — NOT auto-resolving.",
                    transaction.OrderId, gateway.Provider, Format(age),
                    transaction.Amount, transaction.Currency);
                needsAttention++;
            }
            else
            {
                stillPending++;
            }
        }

        var summary = new ReconciliationSummary(
            stuck.Count, settled, stillPending, abandoned, queryFailed, needsAttention);

        if (summary.DidAnything)
            _logger.LogInformation("Reconciliation sweep: {Summary}", summary);

        return summary;
    }

    /// <summary>
    /// A settled amount that differs from what we recorded means our record of the
    /// order disagrees with the provider's. Never silently overwrite it — that is a
    /// finance question, not a code one.
    /// </summary>
    private void WarnOnAmountMismatch(Transaction transaction, TransactionStatusResult result)
    {
        if (result.Amount is { } providerAmount && providerAmount != transaction.Amount)
        {
            _logger.LogCritical(
                "Reconciliation: AMOUNT MISMATCH on {OrderId}. Ours={Ours} Provider={Theirs}. " +
                "Status applied, amount left unchanged — investigate.",
                transaction.OrderId, transaction.Amount, providerAmount);
        }
    }

    private static string Format(TimeSpan age) =>
        age.TotalHours >= 1
            ? $"{age.TotalHours:F1}h"
            : $"{age.TotalMinutes:F0}m";
}
