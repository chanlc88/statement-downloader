using Microsoft.Extensions.Logging.Abstractions;
using StatementDownloader.Actions;
using StatementDownloader.App;
using StatementDownloader.Core;

namespace StatementDownloader.Tests;

/// <summary>Receipts phase 2: rules, the categorizer contract, and classifying items. Made-up orders only.</summary>
public sealed class ClassificationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sd-classify-").FullName;
    private readonly AppPaths _paths;
    private readonly JsonReceiptStore _store;
    private readonly JsonReceiptRuleStore _rules;

    public ClassificationTests()
    {
        _paths = new AppPaths(Path.Combine(_dir, "config.yaml"), _dir);
        _store = new JsonReceiptStore(_paths);
        _rules = new JsonReceiptRuleStore(_paths);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private const string Rentals = "Sample Rentals";
    private const string Studio = "Sample Studio";

    private static AppConfig Config(CategorizeConfig? categorize = null, bool autoConfirm = true, double reviewBelow = 1.0) => new()
    {
        DocumentsRoot = "/tmp",
        Receipts = new ReceiptsConfig
        {
            Entities = [Rentals, Studio], DefaultEntity = Rentals, Categories = ["REPAIRS", "SUPPLIES", "APPLIANCES"],
            Categorize = categorize, AutoConfirmRules = autoConfirm, ReviewBelow = reviewBelow,
        },
        Accounts =
        [
            new AccountConfig { Id = "shop", Name = "Shop", Site = "amazon", Kind = DocumentKind.Receipt, Group = "Personal" },
            new AccountConfig { Id = "hardware", Name = "Hardware", Site = "lowes", Kind = DocumentKind.Receipt, Group = Rentals },
        ],
    };

    private static OrderItem Item(string order, int line, string title, decimal price, string? seller = null, string? product = null) =>
        new() { Id = $"{order}#{line}", Title = title, UnitPrice = price, LineTotal = price, Quantity = 1, Seller = seller, ProductId = product };

    private async Task<OrderRecord> SaveOrderAsync(string account, string number, params OrderItem[] items)
    {
        var o = new OrderRecord
        {
            Id = OrderRecord.MakeId(account, number), AccountId = account, OrderNumber = number, OrderDate = new(2026, 11, 20),
            Status = OrderStatus.Charged, Total = items.Sum(i => i.LineTotal), Items = [.. items],
        };
        await _store.SaveAsync(o);
        return o;
    }

    private async Task<OrderItem> ItemAsync(string key)
    {
        var k = ReceiptClassifier.ParseKey(key)!.Value;
        return (await _store.GetAsync()).Single(o => o.Id == k.OrderId).Items.Single(i => i.Id == k.ItemId);
    }

    private ReceiptClassifier Classifier(AppConfig config, ICategorizer? categorizer = null) =>
        new(config, _store, _rules, () => categorizer, TimeProvider.System);

    /// <summary>Answers with whatever the test gives it, and keeps the requests it got.</summary>
    private sealed class FakeCategorizer(Func<CategorizerRequest, CategorizerResponse> answer) : ICategorizer
    {
        public List<CategorizerRequest> Requests { get; } = [];
        public Task<CategorizerResponse> SuggestAsync(CategorizerRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private static readonly CategorizeConfig Command = new() { Command = "fake" };

    // ---- Rules ----

    [Fact]
    public void The_most_specific_matching_rule_wins()
    {
        var item = Item("1", 1, "Toilet flapper, universal", 8.97m, seller: "Plumbing Co", product: "B000TEST01");
        var personal = Classification.Personal;
        var repairs = new Classification(Purpose.Business, Rentals, "REPAIRS");
        ReceiptRule R(string id, string? seller = null, string? title = null, string? product = null, decimal? min = null, decimal? max = null, Classification? set = null) =>
            new() { Id = id, Seller = seller, TitleContains = title, ProductId = product, MinPrice = min, MaxPrice = max, Set = set ?? repairs };

        Assert.Equal("title", RuleEngine.Match(item, [R("title", title: "FLAPPER")])?.Id);
        Assert.Equal("seller", RuleEngine.Match(item, [R("title", title: "flapper"), R("seller", seller: "plumbing co")])?.Id);
        Assert.Equal("both", RuleEngine.Match(item, [R("seller", seller: "Plumbing Co"), R("both", seller: "Plumbing Co", title: "flapper")])?.Id);
        Assert.Equal("product", RuleEngine.Match(item, [R("both", seller: "Plumbing Co", title: "flapper"), R("product", product: "b000test01")])?.Id);
        Assert.Equal("first", RuleEngine.Match(item, [R("first", title: "toilet"), R("second", title: "flapper")])?.Id);
        Assert.Null(RuleEngine.Match(item, [R("dear", title: "flapper", min: 10m)]));
        Assert.Equal("cheap", RuleEngine.Match(item, [R("cheap", max: 9m, set: personal)])?.Id);
        Assert.Null(RuleEngine.Match(item, [new ReceiptRule { Id = "empty", Set = personal }]));
    }

    [Fact]
    public void A_rule_needs_criteria_and_a_known_entity_and_category()
    {
        string[] entities = [Rentals], categories = ["REPAIRS"];
        Assert.NotNull(RuleEngine.Problem(new ReceiptRule { Set = Classification.Personal }, entities, categories));
        Assert.Null(RuleEngine.Problem(new ReceiptRule { Seller = "X", Set = Classification.Personal }, entities, categories));
        Assert.Null(RuleEngine.Problem(new ReceiptRule { Seller = "X", Set = new(Purpose.Business, "sample rentals", "repairs") }, entities, categories));
        Assert.NotNull(RuleEngine.Problem(new ReceiptRule { Seller = "X", Set = new(Purpose.Business, "Other LLC", "REPAIRS") }, entities, categories));
        Assert.NotNull(RuleEngine.Problem(new ReceiptRule { Seller = "X", Set = new(Purpose.Business, Rentals, "Travel") }, entities, categories));
        Assert.NotNull(RuleEngine.Problem(new ReceiptRule { Seller = "X", MinPrice = 5, MaxPrice = 1, Set = Classification.Personal }, entities, categories));
    }

    // ---- The categorizer's answer ----

    [Fact]
    public void Only_valid_suggestions_for_items_in_the_batch_are_kept()
    {
        var response = new CategorizerResponse
        {
            Suggestions =
            [
                new("a", "business", "sample rentals", "repairs", 0.8, " Plumbing part "),
                new("b", "Personal", "ignored", "ignored", 0.9, null),
                new("c", "business", "Unknown LLC", "REPAIRS", 0.9, null),   // entity not configured
                new("d", "business", Rentals, "Travel", 0.9, null),          // category not configured
                new("e", "business", Rentals, "REPAIRS", 1.5, null),         // confidence out of range
                new("f", "gift", null, null, 0.5, null),                     // not a purpose
                new("zzz", "personal", null, null, 0.5, null),               // not in the batch
                new("a", "personal", null, null, 0.5, null),                 // a second answer for a
                new(null, "personal", null, null, null, null),
            ],
        };
        var valid = response.Validate(["a", "b", "c", "d", "e", "f"], [Rentals, Studio], ["REPAIRS"]);

        Assert.Equal(["a", "b"], valid.Keys.Order());
        Assert.Equal(new Classification(Purpose.Business, Rentals, "REPAIRS"), valid["a"].Value);   // spelled as configured
        Assert.Equal("Plumbing part", valid["a"].Reason);
        Assert.Equal(Classification.Personal, valid["b"].Value);
    }

    // ---- Classifying ----

    [Fact]
    public async Task Rules_decide_first_and_the_categorizer_gets_the_rest()
    {
        await SaveOrderAsync("shop", "111-1", Item("111-1", 1, "Toilet flapper", 8.97m), Item("111-1", 2, "Paperback novel", 12.00m));
        await SaveOrderAsync("hardware", "222-1", Item("222-1", 1, "Dishwasher", 499m));
        await _rules.AddAsync(new ReceiptRule { Id = "r1", TitleContains = "flapper", Set = new(Purpose.Business, Rentals, "REPAIRS") });
        var categorizer = new FakeCategorizer(req => new()
        {
            Suggestions = [.. req.Items.Select(i => i.Title.Contains("novel")
                ? new CategorizerSuggestion(i.Id, "personal", null, null, 0.95, "Book")
                : new CategorizerSuggestion(i.Id, "business", i.StoreEntity ?? req.DefaultEntity, "APPLIANCES", 0.9, "Appliance"))],
        });

        var report = await Classifier(Config(Command), categorizer).RunAsync();

        Assert.Equal((1, 2, 2, 1, 2), (report.Ruled, report.Sent, report.Suggested, report.Confirmed, report.ToReview));
        Assert.Null(report.Error);
        var flapper = await ItemAsync("shop:111-1#1");
        Assert.Equal((ItemState.Confirmed, SuggestionSource.Rule), (flapper.State, flapper.ConfirmedBy));
        Assert.Equal("REPAIRS", flapper.Classification?.Category);
        var novel = await ItemAsync("shop:111-1#2");
        Assert.Equal(ItemState.Suggested, novel.State);
        Assert.Null(novel.Classification);
        Assert.Equal((SuggestionSource.Categorizer, 0.95), (novel.Suggestion!.Source, novel.Suggestion.Confidence));
        Assert.Equal(Rentals, (await ItemAsync("hardware:222-1#1")).Suggestion?.Value.Entity);
        Assert.Equal(1, (await _rules.GetAsync()).Single().Matched);

        // What the categorizer was told: the lists, and per item only what's needed to classify it.
        var request = Assert.Single(categorizer.Requests);
        Assert.Equal(Rentals, request.DefaultEntity);
        Assert.Equal(["REPAIRS", "SUPPLIES", "APPLIANCES"], request.Categories);
        var dishwasher = request.Items.Single(i => i.Title == "Dishwasher");
        Assert.Equal(("hardware:222-1#1", "Hardware", Rentals), (dishwasher.Id, dishwasher.Store, dishwasher.StoreEntity));
        Assert.Null(request.Items.Single(i => i.Title == "Paperback novel").StoreEntity);   // its group isn't an entity

        // Nothing is left new, so a second run asks nothing.
        var again = await Classifier(Config(Command), categorizer).RunAsync();
        Assert.Equal((0, 0), (again.Ruled, again.Sent));
        Assert.Single(categorizer.Requests);
    }

    [Fact]
    public async Task Rules_can_leave_their_matches_for_review_and_confident_suggestions_can_skip_it()
    {
        await SaveOrderAsync("shop", "111-2", Item("111-2", 1, "Flapper", 5m), Item("111-2", 2, "Light bulbs", 9m), Item("111-2", 3, "Gadget", 20m));
        await _rules.AddAsync(new ReceiptRule { Id = "r1", TitleContains = "flapper", Set = new(Purpose.Business, Rentals, "REPAIRS") });
        var categorizer = new FakeCategorizer(req => new()
        {
            Suggestions = [.. req.Items.Select(i => new CategorizerSuggestion(i.Id, "business", Rentals, "SUPPLIES", i.Title == "Gadget" ? 0.5 : 0.97, null))],
        });

        await Classifier(Config(Command, autoConfirm: false, reviewBelow: 0.95), categorizer).RunAsync();

        Assert.Equal(ItemState.Suggested, (await ItemAsync("shop:111-2#1")).State);
        var bulbs = await ItemAsync("shop:111-2#2");
        Assert.Equal((ItemState.Confirmed, SuggestionSource.Categorizer), (bulbs.State, bulbs.ConfirmedBy));
        Assert.Equal(ItemState.Suggested, (await ItemAsync("shop:111-2#3")).State);
    }

    [Fact]
    public async Task A_failed_categorizer_leaves_items_new_and_a_dry_run_saves_nothing()
    {
        await SaveOrderAsync("shop", "111-3", Item("111-3", 1, "Widget", 5m));
        var failing = new FakeCategorizer(_ => throw new CategorizerException("claude isn't signed in."));
        var report = await Classifier(Config(Command), failing).RunAsync();
        Assert.Equal("claude isn't signed in.", report.Error);
        Assert.Equal((0, 1), (report.Sent, report.ToReview));
        Assert.Equal(ItemState.New, (await ItemAsync("shop:111-3#1")).State);

        var working = new FakeCategorizer(req => new() { Suggestions = [.. req.Items.Select(i => new CategorizerSuggestion(i.Id, "personal", null, null, 0.9, null))] });
        var dry = await Classifier(Config(Command), working).RunAsync(dryRun: true);
        Assert.Single(dry.Proposals);
        Assert.Equal(ItemState.New, (await ItemAsync("shop:111-3#1")).State);

        // Without a categorizer configured, it isn't asked at all.
        var unused = new FakeCategorizer(_ => throw new InvalidOperationException());
        var none = await Classifier(Config(categorize: null), unused).RunAsync();
        Assert.Equal((0, null, false), (none.Sent, none.Error, none.CategorizerConfigured));
    }

    [Fact]
    public async Task Cancelled_orders_and_orders_without_items_are_left_out()
    {
        var cancelled = await SaveOrderAsync("shop", "111-4", Item("111-4", 1, "Widget", 5m));
        await _store.UpdateAsync(cancelled.Id, o => o.Status = OrderStatus.Cancelled);
        await SaveOrderAsync("shop", "111-5");
        var categorizer = new FakeCategorizer(_ => new());
        var report = await Classifier(Config(Command), categorizer).RunAsync();
        Assert.Equal((0, 0), (report.Sent, report.ToReview));
        Assert.Empty(categorizer.Requests);
    }

    [Fact]
    public async Task An_item_classified_while_the_categorizer_ran_is_left_as_it_was()
    {
        await SaveOrderAsync("shop", "111-6", Item("111-6", 1, "Widget", 5m));
        var classifier = Classifier(Config(Command));
        var meanwhile = new FakeCategorizer(req =>
        {
            classifier.IgnoreAsync("shop:111-6#1").GetAwaiter().GetResult();
            return new() { Suggestions = [new(req.Items[0].Id, "personal", null, null, 0.9, null)] };
        });
        await Classifier(Config(Command), meanwhile).RunAsync();
        Assert.Equal(ItemState.Ignored, (await ItemAsync("shop:111-6#1")).State);
    }

    [Fact]
    public async Task Examples_are_what_a_person_or_a_rule_decided()
    {
        var o = await SaveOrderAsync("shop", "111-7", Item("111-7", 1, "Paint roller", 7m), Item("111-7", 2, "Gift card", 50m), Item("111-7", 3, "Caulk", 6m), Item("111-7", 4, "New thing", 3m));
        var classifier = Classifier(Config(Command));
        await _store.UpdateAsync(o.Id, x =>
        {
            x.Items[0].State = ItemState.Confirmed; x.Items[0].ConfirmedBy = SuggestionSource.Person; x.Items[0].Classification = new(Purpose.Business, Studio, "SUPPLIES");
            x.Items[1].State = ItemState.Confirmed; x.Items[1].ConfirmedBy = SuggestionSource.Categorizer; x.Items[1].Classification = Classification.Personal;
            x.Items[2].State = ItemState.Ignored;
        });
        var categorizer = new FakeCategorizer(_ => new());
        await Classifier(Config(Command), categorizer).RunAsync();
        var example = Assert.Single(Assert.Single(categorizer.Requests).Examples);
        Assert.Equal(("Paint roller", "business", Studio, "SUPPLIES"), (example.Title, example.Purpose, example.Entity, example.Category));
    }

    [Fact]
    public async Task A_person_accepts_changes_ignores_and_resets_items()
    {
        await SaveOrderAsync("shop", "111-8", Item("111-8", 1, "Drill", 89m), Item("111-8", 2, "Novel", 12m), Item("111-8", 3, "Gift card", 25m));
        var categorizer = new FakeCategorizer(req => new() { Suggestions = [.. req.Items.Select(i => new CategorizerSuggestion(i.Id, "business", Rentals, "SUPPLIES", 0.6, null))] });
        var classifier = Classifier(Config(Command), categorizer);
        await classifier.RunAsync();

        Assert.Equal(1, await classifier.AcceptAsync(["shop:111-8#1", "shop:111-8#9", "nonsense"]));
        var drill = await ItemAsync("shop:111-8#1");
        Assert.Equal((ItemState.Confirmed, SuggestionSource.Person, "SUPPLIES"), (drill.State, drill.ConfirmedBy, drill.Classification?.Category));
        Assert.Equal(0, await classifier.AcceptAsync(["shop:111-8#1"]));   // already confirmed

        Assert.Null(await classifier.SetAsync("shop:111-8#2", Classification.Personal));
        var novel = await ItemAsync("shop:111-8#2");
        Assert.Equal((ItemState.Confirmed, Purpose.Personal, SuggestionSource.Person), (novel.State, novel.Classification?.Purpose, novel.Suggestion?.Source));
        Assert.NotNull(await classifier.SetAsync("shop:111-8#2", new(Purpose.Business, "Nobody LLC", "SUPPLIES")));
        Assert.NotNull(await classifier.SetAsync("shop:999-9#1", Classification.Personal));

        Assert.Null(await classifier.IgnoreAsync("shop:111-8#3"));
        Assert.Equal(ItemState.Ignored, (await ItemAsync("shop:111-8#3")).State);
        Assert.Null(await classifier.ResetAsync("shop:111-8#3"));
        var reset = await ItemAsync("shop:111-8#3");
        Assert.Equal((ItemState.New, null, null), (reset.State, reset.Suggestion, reset.Classification));
    }

    [Fact]
    public async Task A_new_rule_classifies_the_items_waiting_for_review_it_matches()
    {
        await SaveOrderAsync("shop", "112-1", Item("112-1", 1, "Iced coffee, 48 oz", 6m), Item("112-1", 2, "Iced coffee, 12 pack", 9m), Item("112-1", 3, "Iced coffee mug", 12m));
        var classifier = Classifier(Config());
        Assert.Null(await classifier.SetAsync("shop:112-1#3", new(Purpose.Business, Studio, "SUPPLIES")));   // already decided

        var n = await classifier.AddRuleAsync(new ReceiptRule { Id = "r9", TitleContains = "iced coffee", Set = Classification.Personal });

        Assert.Equal(2, n);
        var first = await ItemAsync("shop:112-1#1");
        Assert.Equal((ItemState.Confirmed, SuggestionSource.Rule, Purpose.Personal), (first.State, first.ConfirmedBy, first.Classification?.Purpose));
        Assert.Equal("SUPPLIES", (await ItemAsync("shop:112-1#3")).Classification?.Category);
        Assert.Equal(2, (await _rules.GetAsync()).Single().Matched);
    }

    [Fact]
    public async Task A_reread_keeps_each_items_classification()
    {
        var account = Config().Accounts[0];
        var recorder = new ReceiptRecorder(_dir, _store);
        FoundOrder Found(params FoundItem[] items) => new() { OrderNumber = "111-9", OrderDate = new(2026, 11, 20), Total = items.Sum(i => i.UnitPrice), Charged = true, Items = items };
        await recorder.RecordAsync(account, Found(new FoundItem("Drill", null, 1, 89m)), DateTimeOffset.UtcNow, false);
        await Classifier(Config()).SetAsync("shop:111-9#1", new(Purpose.Business, Rentals, "SUPPLIES"));

        await recorder.RecordAsync(account, Found(new FoundItem("Drill", null, 1, 89m), new FoundItem("Bits", null, 1, 9m)), DateTimeOffset.UtcNow, false);

        var order = (await _store.GetAsync()).Single();
        Assert.Equal((ItemState.Confirmed, "SUPPLIES"), (order.Items[0].State, order.Items[0].Classification?.Category));
        Assert.Equal(ItemState.New, order.Items[1].State);
    }

    [Fact]
    public void Item_keys_name_the_order_and_line()
    {
        Assert.Equal(("amazon:111-0000000-0000001", "111-0000000-0000001#2"), ReceiptClassifier.ParseKey("amazon:111-0000000-0000001#2"));
        Assert.Equal(("home-depot:00052-03914", "00052-03914#1"), ReceiptClassifier.ParseKey("home-depot:00052-03914#1"));
        Assert.Null(ReceiptClassifier.ParseKey("111-1#1"));
        Assert.Null(ReceiptClassifier.ParseKey("amazon:111-1"));
    }

    [Fact]
    public void A_rule_made_from_an_item_matches_it()
    {
        var item = Item("1", 1, "Toilet flapper, universal", 8.97m, seller: "Plumbing Co", product: "B000TEST01");
        var set = new Classification(Purpose.Business, Rentals, "REPAIRS");
        Assert.True(RuleEngine.Matches(ReceiptCommands.RuleFromItem(item, "seller", set), item));
        Assert.Equal("flapper", ReceiptCommands.RuleFromItem(item, "title=flapper", set).TitleContains);
        Assert.True(RuleEngine.Matches(ReceiptCommands.RuleFromItem(item, "product", set), item));
        Assert.Throws<ArgumentException>(() => ReceiptCommands.RuleFromItem(Item("1", 1, "x", 1m), "seller", set));
    }

    // ---- Config ----

    [Fact]
    public void The_receipts_section_is_read_and_checked()
    {
        const string Base = """
            documentsRoot: /tmp/docs
            accounts:
              - { id: shop, site: amazon, kind: receipt, credential: x, group: Personal, folder: "R/{year}", fileName: "{date:yyyy-MM-dd}-{order}.pdf" }
            """;
        var config = ConfigLoader.Parse(Base + """

            receipts:
              entities: [" Sample Rentals ", Sample Studio]
              defaultEntity: sample rentals
              categories: [REPAIRS, SUPPLIES, REPAIRS]
              categorize: { command: pwsh, args: ["-File", "c.ps1"], timeoutMinutes: 2 }
              reviewBelow: 0.9
            """);
        Assert.Equal([Rentals, Studio], config.Receipts.Entities);
        Assert.Equal(["REPAIRS", "SUPPLIES"], config.Receipts.Categories);
        Assert.Equal(("pwsh", 2.0, 40), (config.Receipts.Categorize!.Command, config.Receipts.Categorize.TimeoutMinutes, config.Receipts.Categorize.Examples));
        Assert.True(config.Receipts.AutoConfirmRules);

        // Without entities, the account groups are the entities.
        Assert.Equal(["Personal"], ConfigLoader.Parse(Base).Receipts.EntitiesFor(ConfigLoader.Parse(Base)));
        var bad = Assert.Throws<InvalidDataException>(() => ConfigLoader.Parse(Base + """

            receipts:
              entities: [A]
              defaultEntity: B
              reviewBelow: 2
              categorize: { command: "" }
            """));
        Assert.Contains("defaultEntity", bad.Message);
        Assert.Contains("reviewBelow", bad.Message);
        Assert.Contains("categorize.command", bad.Message);
    }

    // ---- The command ----

    private static bool HasPwsh() =>
        Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator)
            .Any(d => File.Exists(Path.Combine(d, OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh")));

    private CommandCategorizer Script(string body, double timeoutMinutes = 1)
    {
        var script = Path.Combine(_dir, $"cat-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(script, body);
        return new(new CategorizeConfig { Command = "pwsh", Args = ["-NoProfile", "-File", script], TimeoutMinutes = timeoutMinutes },
            Path.Combine(_dir, "categorizer"), NullLogger.Instance);
    }

    private static readonly CategorizerRequest OneItem = new()
    {
        Entities = [Rentals], Categories = ["REPAIRS"],
        Items = [new("shop:1#1", "Widget", null, "Shop", null, 1, 5m, new(2026, 11, 20))],
    };

    [Fact]
    public async Task The_command_gets_the_request_on_stdin_and_answers_on_stdout()
    {
        if (!HasPwsh()) return;
        var echo = Script("""
            $req = [Console]::In.ReadToEnd() | ConvertFrom-Json
            @{ suggestions = @(@{ id = $req.items[0].id; purpose = 'business'; entity = $req.entities[0]; category = 'REPAIRS'; confidence = 0.7; reason = $req.items[0].title }) } | ConvertTo-Json -Depth 5
            """);
        var response = await echo.SuggestAsync(OneItem);
        var s = Assert.Single(response.Suggestions);
        Assert.Equal(("shop:1#1", "business", Rentals, "Widget"), (s.Id, s.Purpose, s.Entity, s.Reason));
        Assert.True(Directory.Exists(Path.Combine(_dir, "categorizer")));
    }

    [Fact]
    public async Task A_failing_or_slow_command_is_a_categorizer_failure()
    {
        if (!HasPwsh()) return;
        var failing = await Assert.ThrowsAsync<CategorizerException>(() => Script("[Console]::Error.WriteLine('claude is not signed in'); exit 3").SuggestAsync(OneItem));
        Assert.Contains("exited with 3: claude is not signed in", failing.Message);
        var garbage = await Assert.ThrowsAsync<CategorizerException>(() => Script("'hello'").SuggestAsync(OneItem));
        Assert.Contains("isn't a response", garbage.Message);
        var slow = await Assert.ThrowsAsync<CategorizerException>(() => Script("Start-Sleep 30", timeoutMinutes: 0.05).SuggestAsync(OneItem));
        Assert.Contains("longer than", slow.Message);
    }
}
