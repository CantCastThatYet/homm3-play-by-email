using System.Diagnostics;

namespace HeroesLobby.Server.Relay;

internal enum WorkerState { Running, Waiting, Release }

/// <summary>
/// A fresh engine, optionally booted before a day change. It waits at the main menu without
/// a player identity. Only its private directory receives the assignment and one-run sign-in.
/// Each engine handles one seat, so no HotA globals or game data leak into the next session.
/// </summary>
internal sealed class MergerWorker : IDisposable
{
    // Matching handoff codes from native/seat_keeper.cpp.
    internal const int Battle = 5, Decision = 6;
    private readonly string profile;
    private readonly string server;
    private readonly Process process;
    private readonly ILogger logger;
    public bool Alive => !process.HasExited;
    public bool Ready => File.Exists(Path.Combine(profile, "ready"));

    public MergerWorker(string game, string launcher, string server, ILogger logger)
    {
        if (OperatingSystem.IsWindows())
        {
            // Never change the local user's game settings. Refuse an installation
            // that would resolve battles before the patch can yield to the player.
            using var machine = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry32);
            using var settings = machine.OpenSubKey(@"SOFTWARE\New World Computing\Heroes of Might and Magic® III\1.0");
            var ini = Path.Combine(game, "_HD3_Data", "Settings", "hota.ini");
            if (settings?.GetValue("Quick Combat") is int quick && quick != 0 ||
                File.ReadLines(ini).Any(QuickCombatEnabled))
                throw new InvalidOperationException("Disable Quick Combat in the dedicated HotA installation before starting a merger.");
        }
        this.server = server;
        this.logger = logger;
        profile = Directory.CreateTempSubdirectory("heroes-post-").FullName;
        try
        {
            var exe = Path.GetFullPath(Path.Combine(game, "h3hota HD.exe"));
            var start = new ProcessStartInfo
            {
                WorkingDirectory = Path.GetFullPath(game), UseShellExecute = false,
                FileName = launcher.Length == 0 ? exe : launcher,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            if (launcher.Length != 0) start.ArgumentList.Add(exe);
            start.Environment["HEROES_POST_PROFILE"] = OperatingSystem.IsWindows() ? profile : @"Z:" + profile.Replace('/', '\\');
            start.Environment["HEROESPOST_MERGE"] = "standby";
            start.Environment["HEROESPOST_MERGE_SERVER"] = server;
            process = Process.Start(start) ?? throw new InvalidOperationException("HotA did not start.");
        }
        catch { Directory.Delete(profile); throw; }
    }

    private static bool QuickCombatEnabled(string line)
    {
        var parts = line.Split('=', 2);
        return parts.Length == 2 && parts[0].Trim() is "<HD.QuickCombat>" or "<Quick Combat>" &&
            parts[1].TrimStart().StartsWith('1');
    }

    public async Task<int> Assign(Guid instance, string token, string name, TimeSpan timeout, Func<WorkerState> status, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(timeout);
        await File.WriteAllTextAsync(Path.Combine(profile, "accounts.ini"), $"{server}\t{token}\t{name}\n", limit.Token);
        var job = Path.Combine(profile, "job");
        await File.WriteAllTextAsync(job + ".pending", $"{instance}\n", limit.Token);
        File.Move(job + ".pending", job);
        // A waiting opponent must stay connected until the player returns.
        // The assignment watchdog only charges time spent doing engine work.
        limit.CancelAfter(Timeout.InfiniteTimeSpan);
        var exit = process.WaitForExitAsync(stop);
        var elapsed = Stopwatch.StartNew();
        while (!exit.IsCompleted)
        {
            var state = status();
            if (state == WorkerState.Release) return 0; // Dispose stops this worker.
            if (state == WorkerState.Waiting) elapsed.Stop();
            else elapsed.Start();
            if (elapsed.Elapsed >= timeout) throw new TimeoutException("Day change timed out.");
            await Task.WhenAny(exit, Task.Delay(TimeSpan.FromSeconds(1), stop));
            stop.ThrowIfCancellationRequested();
        }
        await exit;
        return process.ExitCode;
    }

    public void Dispose()
    {
        try
        {
            if (!process.HasExited) { process.Kill(true); process.WaitForExit(5000); }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        { logger.LogWarning(e, "Could not stop the merger process"); }
        finally { process.Dispose(); }
        try
        {
            foreach (var file in new[] { "accounts.ini", "job", "job.pending", "ready", "ready.pending" })
                File.Delete(Path.Combine(profile, file));
            Directory.Delete(profile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { logger.LogWarning(e, "Could not remove the temporary merger profile"); }
    }
}
