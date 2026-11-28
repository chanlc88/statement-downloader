using Microsoft.Extensions.Logging.Abstractions;
using StatementDownloader.App;
using StatementDownloader.Core;

namespace StatementDownloader.Tests;

/// <summary>Edits to config.yaml reach the running agent without a restart.</summary>
public sealed class ConfigWatcherTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sd-reload-").FullName;
    private string ConfigFile => Path.Combine(_dir, "config.yaml");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Yaml(string account = "1234", string fileName = "{date:yyyy-MM-dd}-1234.pdf", string extra = "", int port = 5187) => $$"""
        documentsRoot: "{{_dir.Replace(Path.DirectorySeparatorChar, '/')}}/docs"
        ui:
          port: {{port}}
        schedule:
          checksPerDay: 2
        accounts:
          - id: card
            site: citi
            kind: statement
            siteOptions: { account: "{{account}}" }
            credential: env:SD_TEST_LOGIN
            folder: Cards
            fileName: "{{fileName}}"
        {{extra}}
        """.ReplaceLineEndings("\n");

    private AppServices Services()
    {
        File.WriteAllText(ConfigFile, Yaml());
        return AppServices.Build(new AppPaths(ConfigFile, Path.Combine(_dir, "data")), NullLoggerFactory.Instance);
    }

    [Fact]
    public async Task An_edited_file_is_applied_to_the_running_config()
    {
        using var s = Services();
        using var w = new ConfigWatcher(s, TimeSpan.FromHours(1));
        var schedule = s.Config.Schedule;
        File.WriteAllText(ConfigFile, Yaml("5678", "{date:yyyy-MM-dd}-5678.pdf", """
              - id: second
                site: citi
                credential: env:SD_TEST_LOGIN
                folder: Cards2
                fileName: "{date:yyyy-MM-dd}.pdf"
            """).Replace("checksPerDay: 2", "checksPerDay: 3"));

        Assert.True(await w.ReloadAsync());
        var card = s.Account("card");
        Assert.Equal("5678", card.SiteOptions["account"]);
        Assert.Equal("{date:yyyy-MM-dd}-5678.pdf", card.FileName);
        Assert.Equal("second", s.Account("second").Id);
        // Updated in place: the notification center holds on to this object.
        Assert.Same(schedule, s.Config.Schedule);
        Assert.Equal(3, s.Config.Schedule.ChecksPerDay);
        Assert.False(await w.ReloadAsync()); // unchanged since
    }

    [Fact]
    public async Task A_file_that_does_not_load_keeps_the_running_config()
    {
        using var s = Services();
        using var w = new ConfigWatcher(s, TimeSpan.FromHours(1));
        File.WriteAllText(ConfigFile, Yaml("5678").Replace("credential: env:SD_TEST_LOGIN", "credential: \"\""));

        Assert.False(await w.ReloadAsync());
        Assert.Equal("1234", s.Account("card").SiteOptions["account"]);

        File.WriteAllText(ConfigFile, Yaml("9012"));
        Assert.True(await w.ReloadAsync());
        Assert.Equal("9012", s.Account("card").SiteOptions["account"]);
    }

    [Fact]
    public async Task A_change_is_picked_up_on_its_own()
    {
        using var s = Services();
        using var w = new ConfigWatcher(s, TimeSpan.FromMilliseconds(200));
        File.WriteAllText(ConfigFile, Yaml("5678"));

        for (var i = 0; i < 50 && s.Account("card").SiteOptions["account"] != "5678"; i++) await Task.Delay(100);
        Assert.Equal("5678", s.Account("card").SiteOptions["account"]);
    }

    [Fact]
    public void Settings_wired_up_at_start_are_reported_as_needing_a_restart()
    {
        var live = ConfigLoader.Parse(Yaml());
        Assert.Empty(ConfigReload.Apply(live, ConfigLoader.Parse(Yaml("5678"))));
        Assert.Equal(["ui.port"], ConfigReload.Apply(live, ConfigLoader.Parse(Yaml(port: 6000))));
    }
}
