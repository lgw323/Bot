using Microsoft.Extensions.Hosting;

namespace DiscordBot.Worker;

internal sealed class DatabaseHeartbeat(Database _database, TestServer _site, Panel _panel, TimeProvider _clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken _stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), _clock);
        do
        {
            await _panel.DatabaseHealth.CheckAsync(_database.RuntimeProbeAsync, _stoppingToken);
            if (_panel.DatabaseHealth.Status == "정상") { _site.LastProbe = _clock.GetUtcNow().ToUnixTimeSeconds(); }
        } while (await timer.WaitForNextTickAsync(_stoppingToken));
    }
}
