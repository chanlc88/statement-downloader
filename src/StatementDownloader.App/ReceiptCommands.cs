using System.Globalization;
using System.Text.Json;
using StatementDownloader.Core;

namespace StatementDownloader.App;

/// <summary>Command line for classifying receipt items (functional spec §10).</summary>
public static class ReceiptCommands
{
    public const string Usage = """
          receipts categorize [--account <id>] [--dry-run] [--limit <n>]
                                     Run rules and the categorizer on items not yet looked at;
                                     --dry-run prints the suggestions without saving them,
                                     --limit asks about the newest n items only
          receipts review [--account <id>] [--state new|suggested|confirmed|ignored|all] [--json]
                                     Items with their suggestions (default: the ones to review)
          receipts accept <item>... | --all [--account <id>]
                                     Confirm suggestions (--all: every suggested item)
          receipts set <item> --personal | --entity <name> --category <name>
                                     [--rule seller|title[=<text>]|product]
                                     Classify an item yourself; --rule also makes a rule from it
          receipts ignore <item>     Not an expense to track
          receipts reset <item>      Back to be looked at again at the next check
          receipts rules list | remove <id>
          receipts rules add [--seller <s>] [--title <text>] [--product <id>] [--min <price>] [--max <price>]
                             (--personal | --entity <name> --category <name>)
        """;

    public static readonly string[] Verbs = ["categorize", "review", "accept", "set", "ignore", "reset", "rules"];

    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    public static async Task<int> RunAsync(AppServices s, List<string> args)
    {
        string? Opt(string name) { var i = args.IndexOf(name); return i >= 0 && i + 1 < args.Count ? args[i + 1] : null; }
        bool Flag(string name) => args.Contains(name);
        var account = Opt("--account") is { } a ? s.Account(a).Id : null;
        var verb = args[1];

        switch (verb)
        {
            case "categorize":
                {
                    var dry = Flag("--dry-run");
                    int? limit = Opt("--limit") is { } l ? int.Parse(l, CultureInfo.InvariantCulture) : null;
                    var report = await s.Classifier.RunAsync(account, dry, limit: limit);
                    foreach (var p in report.Proposals)
                        Console.WriteLine($"{(p.Confirmed ? "confirmed" : "suggested"),-9}  {p.ItemKey}  {Short(p.Title, 60)}  {p.Amount.ToString("C", Us)}\n" +
                                          $"           → {p.Suggestion.Value.Label}{Source(p.Suggestion)}");
                    Console.WriteLine((dry ? "Dry run, nothing saved. " : "") + report.Summary);
                    return report.Error is null ? 0 : 1;
                }

            case "review":
                {
                    var state = Opt("--state") ?? "review";
                    var names = s.Config.Accounts.ToDictionary(x => x.Id, x => x.DisplayName);
                    var rows = (await s.Receipts.GetAsync(account)).Where(ReceiptClassifier.Classifiable)
                        .OrderByDescending(o => o.OrderDate)
                        .SelectMany(o => o.Items.Select(i => (Order: o, Item: i)))
                        .Where(x => state switch
                        {
                            "review" => ReceiptClassifier.NeedsReview(x.Item),
                            "all" => true,
                            _ => x.Item.State.ToString().Equals(state, StringComparison.OrdinalIgnoreCase),
                        }).ToList();
                    if (Flag("--json"))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(rows.Select(x => new
                        {
                            key = ReceiptClassifier.ItemKey(x.Order, x.Item), store = names.GetValueOrDefault(x.Order.AccountId, x.Order.AccountId),
                            date = x.Order.OrderDate, x.Item.Title, x.Item.Seller, x.Item.Quantity, amount = x.Item.Amount,
                            x.Item.State, x.Item.Classification, x.Item.Suggestion,
                        }), JsonFile.Options));
                        return 0;
                    }
                    foreach (var (o, i) in rows)
                    {
                        Console.WriteLine($"{o.OrderDate:yyyy-MM-dd}  {names.GetValueOrDefault(o.AccountId, o.AccountId),-11}  {ReceiptClassifier.ItemKey(o, i)}");
                        Console.WriteLine($"    {i.Quantity} × {Short(i.Title, 80)}  {i.Amount.ToString("C", Us)}");
                        var what = i.State switch
                        {
                            ItemState.Confirmed => $"confirmed: {i.Classification?.Label}",
                            ItemState.Ignored => "ignored",
                            ItemState.Suggested => $"suggested: {i.Suggestion?.Value.Label}{(i.Suggestion is { } sg ? Source(sg) : "")}",
                            _ => "new: no suggestion yet",
                        };
                        Console.WriteLine($"    {what}");
                    }
                    Console.WriteLine($"{rows.Count} item(s), {rows.Sum(x => x.Item.Amount).ToString("C", Us)}.");
                    return 0;
                }

            case "accept":
                {
                    List<string> keys;
                    if (Flag("--all"))
                        keys = (await s.Receipts.GetAsync(account)).Where(ReceiptClassifier.Classifiable)
                            .SelectMany(o => o.Items.Where(i => i.State == ItemState.Suggested).Select(i => ReceiptClassifier.ItemKey(o, i))).ToList();
                    else keys = Items(args, 2);
                    if (keys.Count == 0) { Console.Error.WriteLine("No items given (or none suggested)."); return 1; }
                    var n = await s.Classifier.AcceptAsync(keys);
                    Console.WriteLine($"Confirmed {n} item(s).{(n < keys.Count ? $" {keys.Count - n} had no suggestion to accept." : "")}");
                    return 0;
                }

            case "set":
                {
                    var key = args.ElementAtOrDefault(2) ?? throw new ArgumentException("Which item? receipts set <item> --personal | --entity <name> --category <name>");
                    var value = ClassificationFrom(Flag("--personal"), Opt("--entity"), Opt("--category"));
                    if (await s.Classifier.SetAsync(key, value) is { } problem) { Console.Error.WriteLine(problem); return 1; }
                    Console.WriteLine($"{key}: {value.Label}");
                    if (Opt("--rule") is { } how)
                    {
                        var item = await FindItemAsync(s, key);
                        var rule = RuleFromItem(item, how, value);
                        if (RuleEngine.Problem(rule, s.Config.Receipts.EntitiesFor(s.Config), s.Config.Receipts.Categories) is { } rp) { Console.Error.WriteLine(rp); return 1; }
                        var applied = await s.Classifier.AddRuleAsync(rule);
                        Console.WriteLine($"Rule {rule.Id}: {rule.Describe()} (also classified {applied} item(s) waiting for review)");
                    }
                    return 0;
                }

            case "ignore" or "reset":
                {
                    var keys = Items(args, 2);
                    if (keys.Count == 0) { Console.Error.WriteLine($"Which item? receipts {verb} <item>"); return 1; }
                    foreach (var key in keys)
                    {
                        var problem = verb == "ignore" ? await s.Classifier.IgnoreAsync(key) : await s.Classifier.ResetAsync(key);
                        Console.WriteLine(problem ?? $"{key}: {(verb == "ignore" ? "ignored" : "back to new")}");
                    }
                    return 0;
                }

            case "rules":
                {
                    var sub = args.ElementAtOrDefault(2) ?? "list";
                    if (sub == "list")
                    {
                        var list = await s.ReceiptRules.GetAsync();
                        if (Flag("--json")) { Console.WriteLine(JsonSerializer.Serialize(list, JsonFile.Options)); return 0; }
                        if (list.Count == 0) Console.WriteLine("No rules yet.");
                        foreach (var r in list) Console.WriteLine($"{r.Id}  {r.Describe()}  (matched {r.Matched})");
                        return 0;
                    }
                    if (sub == "remove")
                    {
                        var id = args.ElementAtOrDefault(3) ?? throw new ArgumentException("Which rule? receipts rules remove <id>");
                        if (!await s.ReceiptRules.RemoveAsync(id)) { Console.Error.WriteLine($"No rule {id}."); return 1; }
                        Console.WriteLine($"Removed rule {id}.");
                        return 0;
                    }
                    if (sub == "add")
                    {
                        decimal? Price(string name) => Opt(name) is { } v ? decimal.Parse(v, NumberStyles.Number, CultureInfo.InvariantCulture) : null;
                        var rule = new ReceiptRule
                        {
                            Id = NewRuleId(), Seller = Opt("--seller"), TitleContains = Opt("--title"), ProductId = Opt("--product"),
                            MinPrice = Price("--min"), MaxPrice = Price("--max"),
                            Set = ClassificationFrom(Flag("--personal"), Opt("--entity"), Opt("--category")), CreatedUtc = DateTimeOffset.UtcNow,
                        };
                        var entities = s.Config.Receipts.EntitiesFor(s.Config);
                        if (RuleEngine.Problem(rule, entities, s.Config.Receipts.Categories) is { } problem) { Console.Error.WriteLine(problem); return 1; }
                        rule.Set = RuleEngine.Normalize(rule.Set, entities, s.Config.Receipts.Categories);
                        var applied = await s.Classifier.AddRuleAsync(rule);
                        Console.WriteLine($"Rule {rule.Id}: {rule.Describe()} (classified {applied} item(s) waiting for review)");
                        return 0;
                    }
                    Console.Error.WriteLine("receipts rules list | add | remove <id>");
                    return 1;
                }
        }
        return 1;
    }

    private static Classification ClassificationFrom(bool personal, string? entity, string? category) =>
        personal ? Classification.Personal
        : entity is not null || category is not null ? new Classification(Purpose.Business, entity, category)
        : throw new ArgumentException("Say what it is: --personal, or --entity <name> --category <name>.");

    /// <summary>A rule matching <paramref name="item"/> by seller, title or product id ("title=text" for other title text).</summary>
    public static ReceiptRule RuleFromItem(OrderItem item, string how, Classification set)
    {
        var rule = new ReceiptRule { Id = NewRuleId(), Set = set, CreatedUtc = DateTimeOffset.UtcNow };
        var (kind, text) = how.IndexOf('=') is var eq and > 0 ? (how[..eq], how[(eq + 1)..]) : (how, null);
        switch (kind.ToLowerInvariant())
        {
            case "seller": rule.Seller = text ?? item.Seller ?? throw new ArgumentException("This item has no seller to match."); break;
            case "title": rule.TitleContains = text ?? item.Title; break;
            case "product": rule.ProductId = text ?? item.ProductId ?? throw new ArgumentException("This item has no product id to match."); break;
            default: throw new ArgumentException("--rule takes seller, title, title=<text> or product.");
        }
        return rule;
    }

    private static async Task<OrderItem> FindItemAsync(AppServices s, string key)
    {
        var k = ReceiptClassifier.ParseKey(key) ?? throw new ArgumentException($"'{key}' isn't an item.");
        var order = (await s.Receipts.GetAsync()).FirstOrDefault(o => o.Id == k.OrderId) ?? throw new ArgumentException($"No order {k.OrderId}.");
        return order.Items.FirstOrDefault(i => i.Id == k.ItemId) ?? throw new ArgumentException($"No item {key}.");
    }

    private static List<string> Items(List<string> args, int from) =>
        args.Skip(from).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();

    private static string NewRuleId() => "r" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4));

    private static string Source(Suggestion s) => s.Source switch
    {
        SuggestionSource.Rule => $"  (rule: {s.Reason})",
        SuggestionSource.Categorizer => $"  (AI{(s.Confidence is { } c ? $" {c:0%}" : "")}{(s.Reason is null ? "" : $": {s.Reason}")})",
        _ => "  (you)",
    };

    private static string Short(string s, int n) => s.Length > n ? s[..n] + "…" : s;
}
