namespace Seatwise;

public sealed class PaymentWorker(PaymentSettlement service, ILogger<PaymentWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = 1;
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), stoppingToken);
            try
            {
                await service.ResolveDuePayments(stoppingToken);
                seconds = 1;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                seconds = Math.Min(30, seconds * 2);
                log.LogError("Settlement failed ({Type}). Retrying in {Seconds}s.", error.GetType().Name, seconds);
            }
        }
    }
}

// A slow or failing cleanup must never delay payment settlement.
public sealed class DraftCleanupWorker(ExamService exams, ILogger<DraftCleanupWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await exams.ClearOldDrafts(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogError("Draft cleanup failed ({Type}). Retrying in one minute.", error.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }
}
