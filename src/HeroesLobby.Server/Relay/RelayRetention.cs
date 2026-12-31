namespace HeroesLobby.Server.Relay;

// Opt-in. A long break between turns should never cost a community a game.
internal sealed class RelayRetention(IConfiguration config, RelayHub hub, RelayCaptures captures, ILogger<RelayRetention> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!int.TryParse(config["Relay:ArchiveAfterDays"], out var days) || days is < 1 or > 36500) return;
        using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
        do
        {
            try { hub.ArchiveInactive(DateTimeOffset.UtcNow.AddDays(-days), captures); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { logger.LogWarning(error, "Could not archive inactive games"); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
