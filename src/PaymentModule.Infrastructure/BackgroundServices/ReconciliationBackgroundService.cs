using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PaymentModule.Application.Common.Configuration;
using PaymentModule.Application.Features.Payments.Reconciliation;

namespace PaymentModule.Infrastructure.BackgroundServices;

/// <summary>
/// Periodically runs a reconciliation sweep.
///
/// Deliberately resilient: a sweep that throws must never take the host down, because
/// the provider being unreachable is exactly the condition under which reconciliation
/// matters most. Failures are logged and the next sweep tries again.
/// </summary>
public class ReconciliationBackgroundService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ReconciliationOptions _options;
    private readonly ILogger<ReconciliationBackgroundService> _logger;

    public ReconciliationBackgroundService(
        IServiceProvider serviceProvider,
        IOptions<ReconciliationOptions> options,
        ILogger<ReconciliationBackgroundService> logger)
    {
        _serviceProvider = serviceProvider;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogWarning(
                "Reconciliation is DISABLED. Payments whose notification is lost will stay PENDING indefinitely.");
            return;
        }

        var interval = TimeSpan.FromMinutes(_options.IntervalMinutes);

        _logger.LogInformation(
            "Reconciliation started. Every {Interval} min, transactions pending > {MinAge} min, " +
            "abandon after {Abandon} min, alert after {Alert} h.",
            _options.IntervalMinutes, _options.MinAgeMinutes,
            _options.AbandonAfterMinutes, _options.AlertAfterHours);

        // Let the app finish starting before the first sweep.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<IReconciliationService>();

                await service.ReconcileAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Never let a bad sweep kill the worker — the next one may well succeed.
                _logger.LogError(ex, "Reconciliation sweep failed. Retrying in {Interval} min.",
                    _options.IntervalMinutes);
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _logger.LogInformation("Reconciliation stopped.");
    }
}
