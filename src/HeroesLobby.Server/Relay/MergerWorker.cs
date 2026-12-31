using System.Diagnostics;

namespace HeroesLobby.Server.Relay;

/// <summary>
/// A fresh engine, optionally booted before a day change. It waits at the main menu without
/// a player identity. Only its private directory receives the assignment and one-run sign-in.
/// Each engine handles one seat, so no HotA globals or game data leak into the next session.
/// </summary>
internal sealed class MergerWorker : IDisposable
{
    private readonly string profile;
    private readonly string server;
    private readonly Process process;
    private readonly ILogger logger;
    public bool Alive => !process.HasExited;
    public bool Ready => File.Exists(Path.Combine(profile, "ready"));

    public MergerWorker(string game, string launcher, string server, ILogger logger)
    {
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

    public async Task<int> Assign(Guid instance, string token, string name, bool autoCombat, bool defending, TimeSpan timeout, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(timeout);
        await File.WriteAllTextAsync(Path.Combine(profile, "accounts.ini"), $"{server}\t{token}\t{name}\n", limit.Token);
        var job = Path.Combine(profile, "job");
        var mode = !autoCombat ? "manual" : defending ? "defend" : "ai";
        await File.WriteAllTextAsync(job + ".pending", $"{instance}\n{mode}\n", limit.Token);
        File.Move(job + ".pending", job);
        await process.WaitForExitAsync(limit.Token);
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
