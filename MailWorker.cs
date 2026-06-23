using Microsoft.Extensions.Hosting;

public class MailWorker : BackgroundService
{
    private readonly MailQueue _queue;
    private readonly MailPipeline _pipeline;

    public MailWorker(MailQueue queue, MailPipeline pipeline)
    {
        _queue = queue;
        _pipeline = pipeline;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (_queue.TryDequeue(out var mail))
            {
                await _pipeline.ProcessAsync(mail);
            }

            await Task.Delay(200, stoppingToken);
        }
    }
}
