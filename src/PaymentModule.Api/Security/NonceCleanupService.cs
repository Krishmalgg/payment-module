namespace PaymentModule.Api.Security;

internal sealed class NonceCleanupService(SecurityHeaderValidator validator) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            validator.CleanupExpiredNonces();
    }
}
