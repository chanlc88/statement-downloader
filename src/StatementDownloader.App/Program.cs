using StatementDownloader.App;
using StatementDownloader.Core;
using StatementDownloader.Secrets;
using StatementDownloader.Sites;

const string Usage = """
    statement-downloader — download bills, invoices and statements from your accounts

    Usage: statement-downloader <command> [--config <path>] [--data <folder>]

      serve [--hidden]           Run the background agent and web UI (http://localhost:5187);
                                 --hidden (Windows) hides the window and logs to agent.log
      tick                       Run whatever is due now, once
      check <account>            Full check now, regardless of schedule
      assist <account>           Assisted sign-in (opens a browser window), then a full check
                                 add --capture to save each page visited (for mapping a site)
      status                     Accounts, sign-in states, next windows
      history import <account|--all>
                                 Seed history from files already in the account's folder
      gaps <account>             List the documents missing from the account's history
      fill <account> [--year <yyyy>] [--assist]
                                 Look on the site for the missing documents (or one year's)
                                 and download the ones it still has. For a receipt account,
                                 read every order of that year (default this year)
      map <account> --url <address> [--minutes <n>]
                                 Mapping a new site: opens a Chrome window with the account's profile,
                                 fills its login into sign-in forms (you press Sign in) and saves each
                                 page you visit until you close the window
      receipts list [--account <id>] [--year <yyyy>] [--month <m>] [--json]
                                 Orders on record, with their items
      receipts export [--account <id>] [--year <yyyy>] [--month <m>] [--out <file.csv>]
                                 The same orders as CSV, one row per item (stdout without --out)
    """ + ReceiptCommands.Usage + """

      secrets set-token [name]   Store a token in the OS credential store (default: the Bitwarden
                                 access token; any other name is usable as keychain:<name>)
      secrets test <reference>   Check that a secret reference resolves (prints no secret)
      test-notify                Send a test message to every notification channel
      sites                      List supported sites
      setup-browser              Download the Chromium build used for sign-ins
      pdf-text <file>            Print a PDF's text as the parsers see it (for writing parsers)
      mail recent <from> [hours] Show recent emails from a sender (regex) in the configured mailbox
                                 (for writing emailCode patterns; default the last 72 hours)
      install | uninstall        Start / stop starting the agent at sign-in
      paths                      Show config and data locations
      sites --json               Supported sites with the options each takes (JSON)

    Setting up with an AI agent: these commands do what the Settings page does, with JSON output.
    Run `statement-downloader agent-guide` for instructions written for the agent.

    """ + AgentCommands.Usage;

Console.OutputEncoding = System.Text.Encoding.UTF8;
var argList = args.ToList();
string? configPath = null;
var ci = argList.IndexOf("--config");
if (ci >= 0 && ci + 1 < argList.Count) { configPath = argList[ci + 1]; argList.RemoveRange(ci, 2); }
string? dataPath = null;
var di = argList.IndexOf("--data");
if (di >= 0 && di + 1 < argList.Count) { dataPath = argList[di + 1]; argList.RemoveRange(di, 2); }
var command = argList.FirstOrDefault() ?? "help";
string Arg(int i) => argList.Count > i ? argList[i] : throw new ArgumentException($"Missing argument.\n\n{Usage}");

var paths = AppPaths.Default(configPath is null ? null : Path.GetFullPath(configPath));
if (dataPath is not null) paths = paths with { DataDir = Path.GetFullPath(dataPath) };

try
{
    if (AgentCommands.RunWithoutServices(paths, argList) is { } done) return done;

    switch (command)
    {
        case "help" or "--help" or "-h":
            Console.WriteLine(Usage);
            return 0;

        case "paths":
            Console.WriteLine($"Config: {paths.ConfigFile}\nData:   {paths.DataDir}");
            return 0;

        case "sites":
            foreach (var s in SiteRegistry.All(paths.SitesDir))
            {
                var r = (s as StatementDownloader.Sites.Recipes.RecipeSiteFetcher)?.Recipe;
                var verified = r?.Verified is { } v ? $"verified {v}" : "";
                Console.WriteLine($"{s.SiteId,-20} {s.DisplayName,-40} {verified,-20} {(r is null || r.Source == "built-in" ? "" : r.Source)}");
            }
            Console.WriteLine();
            Console.WriteLine($"Your own recipes go in {paths.SitesDir} (see docs/site-recipes.md).");
            return 0;

        case "pdf-text":
            Console.WriteLine(PdfText.Extract(Arg(1)));
            return 0;

        case "setup-browser":
            return Microsoft.Playwright.Program.Main(["install", "chromium"]);

        case "install":
            // An agent opened in the config folder finds how to set the app up.
            if (File.Exists(paths.ConfigFile))
                foreach (var file in AgentCommands.WriteGuide(paths, Path.GetDirectoryName(paths.ConfigFile)!)) Console.WriteLine($"Wrote {file}");
            return Install.Register(configPath);

        case "uninstall":
            return Install.Unregister();

        case "secrets" when argList.ElementAtOrDefault(1) == "set-token":
            {
                var store = TokenStores.ForCurrentOs();
                var name = argList.ElementAtOrDefault(2) ?? SecretProvider.BitwardenTokenName;
                Console.Write(name == SecretProvider.BitwardenTokenName
                    ? "Paste the Bitwarden machine-account access token, then press Enter: "
                    : $"Paste the value for '{name}', then press Enter: ");
                var token = ReadHidden();
                if (string.IsNullOrWhiteSpace(token)) { Console.Error.WriteLine("No token entered."); return 1; }
                store.Set(name, token.Trim());
                Console.WriteLine(name == SecretProvider.BitwardenTokenName
                    ? $"Saved in {store.Description}."
                    : $"Saved in {store.Description}. Reference it as keychain:{name}.");
                return 0;
            }
    }

    // Before any logger is made: console loggers keep the output they were created with.
    if (command == "serve" && argList.Contains("--hidden")) Install.RunHidden(paths.File("agent.log"));
    using var loggers = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Information));
    using var services = AppServices.Build(paths, loggers);

    switch (command)
    {
        case "serve":
            {
                // A sign-in that was under way when the app last stopped didn't finish.
                foreach (var st in await services.Auth.GetAllAsync())
                    if (st.Status == AuthStatus.Assisting) await services.Auth.SaveAsync(st with { Status = AuthStatus.NeedsAssist });
                using var configWatcher = new ConfigWatcher(services);
                var app = WebUi.Build(services, []);
                Console.WriteLine($"Statement Downloader running at {services.Links.Dashboard}");
                await app.RunAsync();
                return 0;
            }

        case "test-notify":
            {
                var results = await services.Notify.SendTestAsync();
                if (results.Count == 0) Console.WriteLine("No notification channels are configured.");
                foreach (var (channel, error) in results) Console.WriteLine($"{channel}: {error ?? "sent"}");
                return results.All(r => r.Error is null) ? 0 : 2;
            }

        case "tick":
            foreach (var r in await services.Ticks.TickAsync()) Console.WriteLine($"{r.AccountId}: {r.Summary}");
            return 0;

        case "check" or "assist":
            {
                var account = services.Account(Arg(1));
                if (command == "assist") Console.WriteLine("A browser window will open. Finish signing in there (code, CAPTCHA, \"remember me\"); this waits up to 10 minutes.");
                var capture = argList.Contains("--capture");
                var r = await services.Ticks.RunNowAsync(account, interactive: command == "assist", capture: capture);
                StatementDownloader.Sites.BrowserSession.CloseKeptWindows();
                if (capture) Console.WriteLine($"Page snapshots: {services.Paths.DiagnosticsDir(account.Id)}");
                Console.WriteLine($"{r.AccountId}: {r.Summary}");
                return r.Auth is AuthStatus.Healthy or AuthStatus.ExpiringSoon ? 0 : 2;
            }

        case "status":
            {
                foreach (var st in await services.Ticks.GetStatusAsync())
                {
                    var window = st.Estimate is { } e ? $"{e.WindowStart:MM-dd}..{e.WindowEnd:MM-dd} (every ~{e.IntervalDays}d ±{e.SpreadDays})" : "learning";
                    Console.WriteLine($"{st.Account.Id,-22} sign-in: {st.Auth.Status,-13} last: {st.LastDocument?.DocumentDate.ToString("yyyy-MM-dd") ?? "-",-10} window: {window}");
                    Console.WriteLine($"{"",-22} now: {st.Decision.Phase} — {st.Decision.Reason}");
                    foreach (var i in st.OpenIssues) Console.WriteLine($"{"",-22} ! {i.Title}");
                }
                return 0;
            }

        case "history" when argList.ElementAtOrDefault(1) == "import":
            {
                var target = Arg(2);
                var accounts = target == "--all" ? services.Config.Accounts : [services.Account(target)];
                foreach (var a in accounts)
                {
                    var (added, skipped, updated) = await HistoryImport.RunAsync(services, a);
                    Console.WriteLine($"{a.Id}: imported {added}, corrected {updated}, already known {skipped}");
                }
                return 0;
            }

        case "gaps":
            {
                var account = services.Account(Arg(1));
                if (await services.Ticks.GapsAsync(account) is not { } gaps)
                {
                    Console.WriteLine($"{account.Id}: needs at least {GapFinder.MinimumDocuments} {account.KindWord}s on record to know what's missing.");
                    return 0;
                }
                Console.WriteLine(gaps.Quiet
                    ? $"{account.Id}: a {account.KindWord} every ~{gaps.IntervalDays} days when there's activity; {gaps.Slots.Count(s => s.Mark != GapMark.GetMyself)} periods without one ({gaps.Wanted().Count} not checked with the site yet)."
                    : $"{account.Id}: a {account.KindWord} every ~{gaps.IntervalDays} days; {gaps.MissingCount} missing.");
                foreach (var g in gaps.Shown)
                    Console.WriteLine($"  {g.Key,-10} {g.Mark switch { GapMark.NotOnline => "not available online", GapMark.GetMyself => "you're getting it", _ => "missing" }}");
                return 0;
            }

        case "fill":
            {
                var account = services.Account(Arg(1));
                var yi = argList.IndexOf("--year");
                int? year = yi >= 0 ? int.Parse(Arg(yi + 1), System.Globalization.CultureInfo.InvariantCulture) : null;
                var outcome = await services.Ticks.FillGapsAsync(account, year, interactive: argList.Contains("--assist"));
                StatementDownloader.Sites.BrowserSession.CloseKeptWindows();
                Console.WriteLine($"{account.Id}: {outcome.Message}");
                return 0;
            }

        case "mail" when argList.ElementAtOrDefault(1) == "recent":
            {
                if (services.Config.Mailbox is not { } mb) { Console.Error.WriteLine("No mailbox: is set in the config."); return 1; }
                var hours = argList.Count > 3 ? double.Parse(argList[3], System.Globalization.CultureInfo.InvariantCulture) : 72;
                var mail = await new Mailbox(mb, services.Secrets).RecentAsync(Arg(2), DateTimeOffset.Now.AddHours(-hours), 5);
                if (mail.Count == 0) Console.WriteLine("No matching emails.");
                foreach (var m in mail)
                    Console.WriteLine($"{m.Date:yyyy-MM-dd HH:mm} | {m.From} | {m.Subject}\n  {(m.Text.Length > 700 ? m.Text[..700] + "…" : m.Text)}\n");
                return 0;
            }

        case "secrets" when argList.ElementAtOrDefault(1) == "test":
            {
                var reference = Arg(2);
                try
                {
                    var c = await services.Secrets.GetCredentialAsync(reference);
                    Console.WriteLine($"OK: login for user '{c.Username}' (password {c.Password.Length} characters).");
                }
                catch (InvalidDataException)
                {
                    var v = await services.Secrets.GetValueAsync(reference);
                    Console.WriteLine($"OK: value of {v.Length} characters.");
                }
                return 0;
            }

        case "map":
            {
                var account = services.Account(Arg(1));
                var ui = argList.IndexOf("--url");
                var url = ui >= 0 ? Arg(ui + 1) : throw new ArgumentException("Give the page to start on: map <account> --url <address>");
                var mi = argList.IndexOf("--minutes");
                var minutes = mi >= 0 ? double.Parse(Arg(mi + 1), System.Globalization.CultureInfo.InvariantCulture) : 30;
                SiteCredential? login = null;
                try { login = await services.Secrets.GetCredentialAsync(account.Credential); }
                catch (Exception ex) when (ex is not OperationCanceledException) { Console.WriteLine($"Couldn't read the login ({ex.Message}); type it yourself."); }
                var outDir = Path.Combine(services.Paths.DiagnosticsDir(account.Id), "map-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture));
                Console.WriteLine($"A Chrome window opens on {url}. Sign in (your login is filled in; you press Sign in), then visit the pages SD should read. Close the window when you're done (or after {minutes:0} minutes).");
                var saved = await PageRecorder.RecordAsync(Logins.ProfileDir(services.Paths, services.Config, account), url, outDir, login, TimeSpan.FromMinutes(minutes), Console.WriteLine);
                Console.WriteLine($"{account.Id}: saved {saved} page(s) to {outDir}");
                return 0;
            }

        case "receipts" when argList.ElementAtOrDefault(1) is "list" or "export":
            {
                string? Opt(string name) { var i = argList.IndexOf(name); return i >= 0 && i + 1 < argList.Count ? argList[i + 1] : null; }
                int? Num(string name) => Opt(name) is { } v ? int.Parse(v, System.Globalization.CultureInfo.InvariantCulture) : null;
                var account = Opt("--account");
                if (account is not null) account = services.Account(account).Id;
                var orders = ReceiptFilter.Apply(await services.Receipts.GetAsync(), account, Num("--year"), Num("--month"))
                    .OrderBy(o => o.OrderDate).ToList();
                var names = services.Config.Accounts.ToDictionary(a => a.Id, a => a.DisplayName);
                if (argList[1] == "export")
                {
                    var csv = ReceiptCsv.Write(orders, id => names.GetValueOrDefault(id, id));
                    if (Opt("--out") is { } outFile)
                    {
                        await File.WriteAllTextAsync(outFile, csv, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                        Console.WriteLine($"Wrote {orders.Count} order(s), {orders.Sum(o => Math.Max(1, o.Items.Count))} row(s), to {Path.GetFullPath(outFile)}");
                    }
                    else Console.Write(csv);
                    return 0;
                }
                if (argList.Contains("--json"))
                {
                    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(orders, JsonFile.Options));
                    return 0;
                }
                if (orders.Count == 0) { Console.WriteLine("No orders on record."); return 0; }
                var us = System.Globalization.CultureInfo.GetCultureInfo("en-US");
                foreach (var o in orders)
                {
                    var refund = o.RefundTotal > 0 ? $", refunded {o.RefundTotal.ToString("C", us)}" : "";
                    Console.WriteLine($"{o.OrderDate:yyyy-MM-dd}  {o.OrderNumber}  {o.Total.ToString("C", us),10}  {o.Status.ToString().ToLowerInvariant()}{refund}  {o.Card}");
                    foreach (var i in o.Items)
                        Console.WriteLine($"      {i.Quantity} × {(i.Title.Length > 70 ? i.Title[..70] + "…" : i.Title)}  {i.Amount.ToString("C", us)}{(i.Seller is null ? "" : $"  ({i.Seller})")}");
                }
                Console.WriteLine($"{orders.Count} order(s), {orders.Sum(o => o.Total - o.RefundTotal).ToString("C", us)} after refunds.");
                return 0;
            }

        case "receipts" when ReceiptCommands.Verbs.Contains(argList.ElementAtOrDefault(1)):
            return await ReceiptCommands.RunAsync(services, argList);

        default:
            if (await AgentCommands.RunAsync(services, argList) is { } code) return code;
            Console.Error.WriteLine($"Unknown command '{command}'.\n\n{Usage}");
            return 1;
    }
}
catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException or ArgumentException or SettingsProblem)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static string ReadHidden()
{
    if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
    var sb = new System.Text.StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return sb.ToString(); }
        if (key.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
        if (!char.IsControl(key.KeyChar)) sb.Append(key.KeyChar);
    }
}
