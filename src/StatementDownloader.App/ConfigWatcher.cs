using Microsoft.Extensions.Logging;
using StatementDownloader.Core;

namespace StatementDownloader.App;

/// <summary>
/// Reloads config.yaml into the running agent when the file changes (an edit by hand, another
/// program, or a copy over it), so no restart is needed. A file that doesn't load is logged and
/// the running config is kept. Uses a file watcher plus a slow poll, since watchers can miss events.
/// </summary>
public sealed class ConfigWatcher : IDisposable
{
    private readonly AppServices s;
    private readonly ILogger log;
    private readonly FileSystemWatcher? watcher;
    private readonly Timer debounce;
    private readonly Timer poll;
    private string? lastText;
    private string? lastProblem;
    private (DateTime, long) lastStamp;

    public ConfigWatcher(AppServices services, TimeSpan? pollEvery = null)
    {
        s = services;
        log = s.Loggers.CreateLogger<ConfigWatcher>();
        var path = s.Paths.ConfigFile;
        lastText = Read(path);
        lastStamp = Stamp(path);
        debounce = new Timer(_ => _ = ReloadAsync(), null, Timeout.Infinite, Timeout.Infinite);
        var every = pollEvery ?? TimeSpan.FromSeconds(30);
        poll = new Timer(_ => { if (Stamp(path) is var now && now != lastStamp) { lastStamp = now; Soon(); } }, null, every, every);
        try
        {
            watcher = new FileSystemWatcher(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            watcher.Changed += (_, _) => Soon();
            watcher.Created += (_, _) => Soon();
            watcher.Renamed += (_, _) => Soon();
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) { log.LogWarning("Not watching config.yaml ({Error}); checking it every {Seconds}s instead.", ex.Message, every.TotalSeconds); }
    }

    // Writers often save in several steps; wait for them to finish.
    private void Soon() => debounce.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

    /// <summary>Loads config.yaml and applies it if it changed. Returns true when it was applied.</summary>
    public async Task<bool> ReloadAsync()
    {
        await SettingsService.ConfigLock.WaitAsync();
        try
        {
            var path = s.Paths.ConfigFile;
            lastStamp = Stamp(path);
            var text = Read(path);
            if (text is null || text == lastText) return false;
            AppConfig fresh;
            try { fresh = ConfigLoader.Parse(text); }
            catch (Exception ex)
            {
                if (ex.Message != lastProblem) log.LogWarning("config.yaml changed but doesn't load, so the previous settings stay in use: {Error}", ex.Message);
                lastProblem = ex.Message;
                return false;
            }
            lastText = text; lastProblem = null;
            var restart = ConfigReload.Apply(s.Config, fresh);
            foreach (var a in fresh.Accounts.Where(a => !s.Sites.ContainsKey(a.Site)))
                log.LogWarning("Account {Account} uses unknown site '{Site}'.", a.Id, a.Site);
            log.LogInformation("Reloaded config.yaml ({Count} accounts).", fresh.Accounts.Count);
            if (restart.Count > 0) log.LogWarning("These config.yaml changes take effect after a restart: {Settings}", string.Join(", ", restart));
            return true;
        }
        catch (Exception ex) { log.LogWarning("Couldn't reload config.yaml: {Error}", ex.Message); return false; }
        finally { SettingsService.ConfigLock.Release(); }
    }

    private static string? Read(string path)
    {
        for (var i = 0; i < 5; i++)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : null; }
            catch (IOException) { Thread.Sleep(200); }
        }
        return null;
    }

    private static (DateTime, long) Stamp(string path)
    {
        try { var f = new FileInfo(path); return f.Exists ? (f.LastWriteTimeUtc, f.Length) : default; }
        catch (IOException) { return default; }
    }

    public void Dispose()
    {
        watcher?.Dispose();
        debounce.Dispose();
        poll.Dispose();
    }
}
