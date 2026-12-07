namespace LicensingWorkflow.Api.Import;

internal sealed class ImportWorker(
    BatchImporter importer, IConfiguration configuration, ILogger<ImportWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(configuration["Import:InboxPath"]))
            return;

        var interval = configuration.GetValue("Import:PollInterval", TimeSpan.FromMinutes(1));
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                await importer.RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Could not scan the legacy import inbox");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
