namespace PaymentModule.Application.Common.Configuration;

/// <summary>
/// Binds the "Reconciliation" configuration section.
///
/// The defaults encode a deliberate policy: wait long enough that a normal webhook
/// would have arrived, then ask repeatedly, and escalate rather than guess.
/// </summary>
public class ReconciliationOptions
{
    /// <summary>Turn the background sweep off without removing the service.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often to sweep.</summary>
    public int IntervalMinutes { get; set; } = 5;

    /// <summary>
    /// Ignore transactions younger than this. A webhook for a healthy payment normally
    /// arrives within seconds; sweeping sooner just races the notification.
    /// </summary>
    public int MinAgeMinutes { get; set; } = 5;

    /// <summary>Max transactions per sweep, so a backlog cannot stall the worker or hammer the provider.</summary>
    public int BatchSize { get; set; } = 50;

    /// <summary>
    /// How long to keep asking before treating "provider has no record" as an abandoned
    /// checkout. Only ever applied when the provider confirms it has NO record, so no
    /// money can be involved.
    /// </summary>
    public int AbandonAfterMinutes { get; set; } = 60;

    /// <summary>
    /// How long a payment may stay PENDING *at the provider* before a human is alerted.
    /// This never changes the payment — it only escalates.
    /// </summary>
    public int AlertAfterHours { get; set; } = 24;
}
