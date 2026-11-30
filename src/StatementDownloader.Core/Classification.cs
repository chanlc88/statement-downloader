using System.Globalization;
using System.Text.Json.Serialization;

namespace StatementDownloader.Core;

// Receipts phase 2: classifying items as business (an entity and an expense category) or personal.
// Rules decide first, then the categorizer command suggests, then a person confirms. See
// docs/receipts/functional-spec.md §6–§7.

public enum Purpose { Business, Personal }

public enum SuggestionSource { Rule, Categorizer, Person }

/// <summary>What an item is: personal, or business for an entity with an expense category.</summary>
public sealed record Classification(Purpose Purpose, string? Entity = null, string? Category = null)
{
    public static readonly Classification Personal = new(Purpose.Personal);

    [JsonIgnore]
    public string Label => Purpose == Purpose.Personal ? "Personal" : $"Business · {Entity} · {Category}";
}

/// <summary>A proposed classification, with where it came from.</summary>
public sealed record Suggestion(Classification Value, SuggestionSource Source, double? Confidence, string? Reason, string? RuleId, DateTimeOffset AtUtc);

/// <summary>"Items matching this are classified as that." Every criterion given must match.</summary>
public sealed class ReceiptRule
{
    public string Id { get; set; } = "";
    /// <summary>The seller, exactly (ignoring case).</summary>
    public string? Seller { get; set; }
    /// <summary>Text the title contains (ignoring case).</summary>
    public string? TitleContains { get; set; }
    /// <summary>The store's product id (Amazon's ASIN), exactly.</summary>
    public string? ProductId { get; set; }
    public decimal? MinPrice { get; set; }
    public decimal? MaxPrice { get; set; }
    public Classification Set { get; set; } = Classification.Personal;
    public DateTimeOffset CreatedUtc { get; set; }
    /// <summary>How many items it has classified.</summary>
    public int Matched { get; set; }

    [JsonIgnore]
    public bool HasCriteria => Seller is not null || TitleContains is not null || ProductId is not null || MinPrice is not null || MaxPrice is not null;

    public string Describe()
    {
        var parts = new List<string>();
        if (ProductId is not null) parts.Add($"product is {ProductId}");
        if (Seller is not null) parts.Add($"seller is \"{Seller}\"");
        if (TitleContains is not null) parts.Add($"title contains \"{TitleContains}\"");
        if (MinPrice is not null) parts.Add($"price ≥ {MinPrice.Value.ToString("0.00", CultureInfo.InvariantCulture)}");
        if (MaxPrice is not null) parts.Add($"price ≤ {MaxPrice.Value.ToString("0.00", CultureInfo.InvariantCulture)}");
        return string.Join(" and ", parts) + " → " + Set.Label;
    }
}

public static class RuleEngine
{
    /// <summary>
    /// The rule for <paramref name="item"/>: the most specific one that matches (product id, then
    /// seller and title together, then seller, then title, then price alone), and among equally
    /// specific ones the first listed.
    /// </summary>
    public static ReceiptRule? Match(OrderItem item, IReadOnlyList<ReceiptRule> rules) =>
        rules.Select((r, i) => (Rule: r, Index: i))
            .Where(x => Matches(x.Rule, item))
            .OrderBy(x => Rank(x.Rule)).ThenBy(x => x.Index)
            .Select(x => x.Rule).FirstOrDefault();

    public static bool Matches(ReceiptRule rule, OrderItem item)
    {
        if (!rule.HasCriteria) return false;
        if (rule.ProductId is { } p && !string.Equals(p, item.ProductId, StringComparison.OrdinalIgnoreCase)) return false;
        if (rule.Seller is { } s && !string.Equals(s.Trim(), item.Seller?.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        if (rule.TitleContains is { } t && !item.Title.Contains(t, StringComparison.OrdinalIgnoreCase)) return false;
        if (rule.MinPrice is { } min && item.UnitPrice < min) return false;
        if (rule.MaxPrice is { } max && item.UnitPrice > max) return false;
        return true;
    }

    private static int Rank(ReceiptRule r) =>
        r.ProductId is not null ? 0
        : r.Seller is not null && r.TitleContains is not null ? 1
        : r.Seller is not null ? 2
        : r.TitleContains is not null ? 3
        : 4;

    /// <summary>Why <paramref name="rule"/> can't be used, or null.</summary>
    public static string? Problem(ReceiptRule rule, IReadOnlyList<string> entities, IReadOnlyList<string> categories)
    {
        if (!rule.HasCriteria) return "A rule needs something to match: a seller, title text, product id or price range.";
        if (rule.MinPrice > rule.MaxPrice) return "The lowest price is above the highest.";
        return ClassificationProblem(rule.Set, entities, categories);
    }

    /// <summary>Why <paramref name="c"/> isn't a usable classification, or null.</summary>
    public static string? ClassificationProblem(Classification c, IReadOnlyList<string> entities, IReadOnlyList<string> categories)
    {
        if (c.Purpose == Purpose.Personal) return null;
        if (c.Entity is null || !entities.Contains(c.Entity, StringComparer.OrdinalIgnoreCase))
            return $"'{c.Entity}' isn't one of the entities ({string.Join(", ", entities)}).";
        if (c.Category is null || !categories.Contains(c.Category, StringComparer.OrdinalIgnoreCase))
            return categories.Count == 0 ? "No categories are set up: list them under receipts.categories in config.yaml."
                : $"'{c.Category}' isn't one of the categories ({string.Join(", ", categories)}).";
        return null;
    }

    /// <summary><paramref name="c"/> with its entity and category spelled as configured.</summary>
    public static Classification Normalize(Classification c, IReadOnlyList<string> entities, IReadOnlyList<string> categories) =>
        c.Purpose == Purpose.Personal ? Classification.Personal
        : new(Purpose.Business,
            entities.FirstOrDefault(e => string.Equals(e, c.Entity, StringComparison.OrdinalIgnoreCase)) ?? c.Entity,
            categories.FirstOrDefault(k => string.Equals(k, c.Category, StringComparison.OrdinalIgnoreCase)) ?? c.Category);
}

public interface IReceiptRuleStore
{
    Task<IReadOnlyList<ReceiptRule>> GetAsync(CancellationToken ct = default);
    Task AddAsync(ReceiptRule rule, CancellationToken ct = default);
    Task<bool> RemoveAsync(string id, CancellationToken ct = default);
    /// <summary>Adds to each rule's match count.</summary>
    Task CountMatchesAsync(IReadOnlyDictionary<string, int> matches, CancellationToken ct = default);
}

public sealed class JsonReceiptRuleStore(AppPaths paths) : IReceiptRuleStore
{
    private string FilePath => paths.File("receipt-rules.json");

    public async Task<IReadOnlyList<ReceiptRule>> GetAsync(CancellationToken ct = default) =>
        await JsonFile.ReadAsync<List<ReceiptRule>>(FilePath, ct) ?? [];

    public Task AddAsync(ReceiptRule rule, CancellationToken ct = default) =>
        JsonFile.UpdateAsync<List<ReceiptRule>>(FilePath, all => all.Add(rule), ct);

    public Task<bool> RemoveAsync(string id, CancellationToken ct = default) =>
        JsonFile.UpdateAsync<List<ReceiptRule>, bool>(FilePath, all => all.RemoveAll(r => r.Id == id) > 0, ct);

    public Task CountMatchesAsync(IReadOnlyDictionary<string, int> matches, CancellationToken ct = default) =>
        matches.Count == 0 ? Task.CompletedTask
        : JsonFile.UpdateAsync<List<ReceiptRule>>(FilePath, all =>
        {
            foreach (var r in all) if (matches.TryGetValue(r.Id, out var n)) r.Matched += n;
        }, ct);
}

// ---- The categorizer command's contract (functional spec §7.1) ----

public sealed record CategorizerRequest
{
    public int Version { get; init; } = 1;
    public IReadOnlyList<string> Purposes { get; init; } = ["business", "personal"];
    public IReadOnlyList<string> Entities { get; init; } = [];
    /// <summary>The business most items belong to.</summary>
    public string? DefaultEntity { get; init; }
    public IReadOnlyList<string> Categories { get; init; } = [];
    public IReadOnlyList<CategorizerExample> Examples { get; init; } = [];
    public IReadOnlyList<CategorizerItem> Items { get; init; } = [];
}

/// <summary>A confirmed item, to show the categorizer how you classify.</summary>
public sealed record CategorizerExample(string Title, string? Seller, string Store, decimal Price, string Purpose, string? Entity, string? Category);

/// <summary>
/// An item to classify. Only what's needed to classify it: no addresses, names, card numbers or
/// order totals. <see cref="StoreEntity"/> is the store account's group when that's an entity
/// (a store used only for one business).
/// </summary>
public sealed record CategorizerItem(string Id, string Title, string? Seller, string Store, string? StoreEntity, int Quantity, decimal Price, DateOnly OrderDate);

public sealed record CategorizerResponse
{
    public List<CategorizerSuggestion> Suggestions { get; init; } = [];

    /// <summary>
    /// The usable suggestions, by item id: for an item in the batch, a purpose that's business or
    /// personal, and for business an entity and category from the lists (spelled as configured),
    /// with a confidence from 0 to 1 when one is given. Everything else is dropped.
    /// </summary>
    public IReadOnlyDictionary<string, (Classification Value, double? Confidence, string? Reason)> Validate(
        IReadOnlyCollection<string> batchIds, IReadOnlyList<string> entities, IReadOnlyList<string> categories)
    {
        var ids = batchIds.ToHashSet(StringComparer.Ordinal);
        var valid = new Dictionary<string, (Classification, double?, string?)>(StringComparer.Ordinal);
        foreach (var s in Suggestions ?? [])
        {
            if (s?.Id is null || !ids.Contains(s.Id) || valid.ContainsKey(s.Id)) continue;
            if (s.Confidence is { } c && (double.IsNaN(c) || c < 0 || c > 1)) continue;
            Classification value;
            if (string.Equals(s.Purpose, "personal", StringComparison.OrdinalIgnoreCase)) value = Classification.Personal;
            else if (string.Equals(s.Purpose, "business", StringComparison.OrdinalIgnoreCase)) value = new(Purpose.Business, s.Entity?.Trim(), s.Category?.Trim());
            else continue;
            if (RuleEngine.ClassificationProblem(value, entities, categories) is not null) continue;
            var reason = s.Reason?.Trim();
            if (reason is { Length: > 300 }) reason = reason[..300];
            valid[s.Id] = (RuleEngine.Normalize(value, entities, categories), s.Confidence, string.IsNullOrEmpty(reason) ? null : reason);
        }
        return valid;
    }
}

public sealed record CategorizerSuggestion(string? Id, string? Purpose, string? Entity, string? Category, double? Confidence, string? Reason);

public interface ICategorizer
{
    Task<CategorizerResponse> SuggestAsync(CategorizerRequest request, CancellationToken ct = default);
}

/// <summary>The categorizer failed: it exited with an error, timed out, or printed something that isn't a response.</summary>
public sealed class CategorizerException(string message) : Exception(message);

// ---- Running it ----

public sealed record ClassifyProposal(string ItemKey, string Store, DateOnly OrderDate, string Title, decimal Amount, Suggestion Suggestion, bool Confirmed);

public sealed record ClassifyReport
{
    /// <summary>Items a rule classified.</summary>
    public int Ruled { get; init; }
    /// <summary>Items the categorizer was asked about.</summary>
    public int Sent { get; init; }
    /// <summary>Items the categorizer gave a usable suggestion for.</summary>
    public int Suggested { get; init; }
    /// <summary>Items confirmed without review (auto-confirming rules, confident suggestions).</summary>
    public int Confirmed { get; init; }
    /// <summary>Items now waiting for you (new or suggested).</summary>
    public int ToReview { get; init; }
    /// <summary>Why the categorizer couldn't be used, or null.</summary>
    public string? Error { get; init; }
    /// <summary>Whether a categorizer is configured (so an issue about it can be resolved).</summary>
    public bool CategorizerConfigured { get; init; }
    public IReadOnlyList<ClassifyProposal> Proposals { get; init; } = [];

    public string Summary =>
        $"{Ruled} item(s) matched a rule, {Suggested} of {Sent} got a suggestion, {Confirmed} confirmed; {ToReview} to review." +
        (Error is null ? "" : $" Categorizer: {Error}");
}

/// <summary>
/// Classifies receipt items: rules first, then the categorizer for what's left, then a person.
/// Changes are written order by order as the order is on file at that moment, so a check
/// recording orders at the same time isn't overwritten, and an item someone classified in the
/// meantime is left alone.
/// </summary>
public sealed class ReceiptClassifier(AppConfig config, IReceiptStore store, IReceiptRuleStore rules, Func<ICategorizer?> categorizer, TimeProvider clock)
{
    /// <summary>At most this many items per categorizer call.</summary>
    public const int BatchSize = 100;

    /// <summary>"&lt;account&gt;:&lt;order&gt;#&lt;itemKey&gt;", unique across stores.</summary>
    public static string ItemKey(OrderRecord order, OrderItem item) => $"{order.AccountId}:{item.Id}";

    /// <summary>The order id and item id in an item key.</summary>
    public static (string OrderId, string ItemId)? ParseKey(string key)
    {
        var colon = key.IndexOf(':');
        var hash = key.LastIndexOf('#');
        if (colon <= 0 || hash <= colon + 1) return null;
        return (key[..hash], key[(colon + 1)..]);
    }

    public static bool NeedsReview(OrderItem item) => item.State is ItemState.New or ItemState.Suggested;

    /// <summary>Orders whose items are classified: not cancelled, with items read.</summary>
    public static bool Classifiable(OrderRecord order) => order.Status != OrderStatus.Cancelled && order.Items.Count > 0;

    private IReadOnlyList<string> Entities => config.Receipts.EntitiesFor(config);
    private IReadOnlyList<string> Categories => config.Receipts.Categories;

    /// <summary>Runs rules and the categorizer on items not yet looked at (all accounts, or one).</summary>
    /// <param name="limit">Ask the categorizer about at most this many items (newest first), e.g. to try it out.</param>
    public async Task<ClassifyReport> RunAsync(string? accountId = null, bool dryRun = false, CancellationToken ct = default, int? limit = null)
    {
        var settings = config.Receipts;
        var now = clock.GetUtcNow();
        var accounts = config.Accounts.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        var orders = (await store.GetAsync(accountId, ct)).Where(o => accounts.ContainsKey(o.AccountId) && Classifiable(o)).ToList();
        var ruleList = await rules.GetAsync(ct);
        var proposals = new List<ClassifyProposal>();
        var matchCounts = new Dictionary<string, int>();
        // What to write, per order: item id → new state, classification and suggestion.
        var changes = new Dictionary<string, Dictionary<string, (ItemState State, Suggestion Suggestion, SuggestionSource? ConfirmedBy)>>();
        void Change(OrderRecord o, OrderItem i, Suggestion s, bool confirm)
        {
            if (!changes.TryGetValue(o.Id, out var m)) changes[o.Id] = m = [];
            m[i.Id] = (confirm ? ItemState.Confirmed : ItemState.Suggested, s, confirm ? s.Source : null);
            proposals.Add(new(ItemKey(o, i), accounts[o.AccountId].DisplayName, o.OrderDate, i.Title, i.Amount, s, confirm));
        }

        var waiting = new List<(OrderRecord Order, OrderItem Item)>();
        var ruled = 0;
        foreach (var o in orders)
            foreach (var i in o.Items.Where(i => i.State == ItemState.New))
            {
                if (RuleEngine.Match(i, ruleList) is { } rule && RuleEngine.ClassificationProblem(rule.Set, Entities, Categories) is null)
                {
                    Change(o, i, new(RuleEngine.Normalize(rule.Set, Entities, Categories), SuggestionSource.Rule, null, rule.Describe(), rule.Id, now), settings.AutoConfirmRules);
                    matchCounts[rule.Id] = matchCounts.GetValueOrDefault(rule.Id) + 1;
                    ruled++;
                }
                else waiting.Add((o, i));
            }

        if (limit is { } max) waiting = waiting.OrderByDescending(x => x.Order.OrderDate).Take(Math.Max(0, max)).ToList();
        string? error = null;
        int sent = 0, suggested = 0;
        var cat = settings.Categorize is null ? null : categorizer();
        if (cat is not null && waiting.Count > 0)
        {
            if (Categories.Count == 0) error = "no categories are set up (receipts.categories in config.yaml).";
            else
            {
                var examples = Examples(await store.GetAsync(null, ct), accounts, settings.Categorize!.Examples);
                foreach (var batch in waiting.Chunk(BatchSize))
                {
                    var items = batch.Select(x => Item(x.Order, x.Item, accounts[x.Order.AccountId])).ToList();
                    var request = new CategorizerRequest
                    {
                        Entities = Entities, DefaultEntity = settings.DefaultEntity, Categories = Categories, Examples = examples, Items = items,
                    };
                    CategorizerResponse response;
                    try { response = await cat.SuggestAsync(request, ct); }
                    catch (CategorizerException ex) { error = ex.Message; break; }
                    sent += items.Count;
                    var valid = response.Validate(items.Select(x => x.Id).ToList(), Entities, Categories);
                    foreach (var (o, i) in batch)
                    {
                        if (!valid.TryGetValue(ItemKey(o, i), out var v)) continue;
                        suggested++;
                        var confident = v.Confidence is { } c && c >= settings.ReviewBelow && settings.ReviewBelow < 1.0;
                        Change(o, i, new(v.Value, SuggestionSource.Categorizer, v.Confidence, v.Reason, null, now), confident);
                    }
                }
            }
        }

        if (!dryRun)
        {
            foreach (var (orderId, items) in changes)
                await store.UpdateAsync(orderId, order =>
                {
                    foreach (var item in order.Items)
                    {
                        // Someone may have classified it since this run read the order.
                        if (item.State != ItemState.New || !items.TryGetValue(item.Id, out var c)) continue;
                        item.State = c.State;
                        item.Suggestion = c.Suggestion;
                        item.ConfirmedBy = c.ConfirmedBy;
                        item.Classification = c.State == ItemState.Confirmed ? c.Suggestion.Value : null;
                    }
                }, ct);
            await rules.CountMatchesAsync(matchCounts, ct);
        }

        var confirmed = proposals.Count(p => p.Confirmed);
        var toReview = orders.Sum(o => o.Items.Count(NeedsReview)) - confirmed;
        return new ClassifyReport
        {
            Ruled = ruled, Sent = sent, Suggested = suggested, Confirmed = confirmed, ToReview = toReview, Error = error,
            CategorizerConfigured = settings.Categorize is not null, Proposals = proposals,
        };
    }

    private CategorizerItem Item(OrderRecord o, OrderItem i, AccountConfig account) =>
        new(ItemKey(o, i), i.Title, i.Seller, account.DisplayName, StoreEntity(account), i.Quantity, i.UnitPrice, o.OrderDate);

    private string? StoreEntity(AccountConfig account) =>
        account.Group is { } g && config.Receipts.Entities.Count > 0 ? config.Receipts.Entities.FirstOrDefault(e => string.Equals(e, g, StringComparison.OrdinalIgnoreCase)) : null;

    /// <summary>The newest confirmed items a person or a rule decided (not the categorizer on its own), so it doesn't learn from itself.</summary>
    private static List<CategorizerExample> Examples(IReadOnlyList<OrderRecord> all, Dictionary<string, AccountConfig> accounts, int count) =>
        count <= 0 ? []
        : all.Where(o => accounts.ContainsKey(o.AccountId)).OrderByDescending(o => o.OrderDate)
            .SelectMany(o => o.Items.Where(i => i.State == ItemState.Confirmed && i.Classification is not null && i.ConfirmedBy is SuggestionSource.Person or SuggestionSource.Rule)
                .Select(i => new CategorizerExample(i.Title, i.Seller, accounts[o.AccountId].DisplayName, i.UnitPrice,
                    i.Classification!.Purpose == Purpose.Business ? "business" : "personal", i.Classification.Entity, i.Classification.Category)))
            .Take(count).ToList();

    /// <summary>
    /// Adds a rule and applies it to the items still waiting for review (new or suggested) that it
    /// matches, as it would have if it had existed when they were recorded. Confirmed and ignored
    /// items stay as they are. Returns how many items it classified.
    /// </summary>
    public async Task<int> AddRuleAsync(ReceiptRule rule, CancellationToken ct = default)
    {
        await rules.AddAsync(rule, ct);
        var now = clock.GetUtcNow();
        var value = RuleEngine.Normalize(rule.Set, Entities, Categories);
        var suggestion = new Suggestion(value, SuggestionSource.Rule, null, rule.Describe(), rule.Id, now);
        var confirm = config.Receipts.AutoConfirmRules;
        var n = 0;
        foreach (var order in (await store.GetAsync(null, ct)).Where(o => Classifiable(o) && o.Items.Any(i => NeedsReview(i) && RuleEngine.Matches(rule, i))))
            await store.UpdateAsync(order.Id, o =>
            {
                foreach (var item in o.Items.Where(i => NeedsReview(i) && RuleEngine.Matches(rule, i)))
                {
                    item.State = confirm ? ItemState.Confirmed : ItemState.Suggested;
                    item.Suggestion = suggestion;
                    item.Classification = confirm ? value : null;
                    item.ConfirmedBy = confirm ? SuggestionSource.Rule : null;
                    n++;
                }
            }, ct);
        if (n > 0) await rules.CountMatchesAsync(new Dictionary<string, int> { [rule.Id] = n }, ct);
        return n;
    }

    // ---- A person's decisions ----

    /// <summary>Confirms the suggestions on these items. Returns how many were confirmed (items without a suggestion are skipped).</summary>
    public async Task<int> AcceptAsync(IEnumerable<string> itemKeys, CancellationToken ct = default)
    {
        var n = 0;
        foreach (var group in Keys(itemKeys))
            await store.UpdateAsync(group.Key, order =>
            {
                foreach (var item in order.Items.Where(i => group.Contains(i.Id) && i.State == ItemState.Suggested && i.Suggestion is not null))
                {
                    item.State = ItemState.Confirmed;
                    item.Classification = item.Suggestion!.Value;
                    item.ConfirmedBy = SuggestionSource.Person;
                    n++;
                }
            }, ct);
        return n;
    }

    /// <summary>Classifies an item as a person decided. Null when done, otherwise why not.</summary>
    public async Task<string?> SetAsync(string itemKey, Classification value, CancellationToken ct = default)
    {
        if (RuleEngine.ClassificationProblem(value, Entities, Categories) is { } problem) return problem;
        value = RuleEngine.Normalize(value, Entities, Categories);
        var now = clock.GetUtcNow();
        return await ChangeAsync(itemKey, item =>
        {
            item.State = ItemState.Confirmed;
            item.Classification = value;
            item.ConfirmedBy = SuggestionSource.Person;
            // A person's choice that differs from the suggestion becomes the suggestion of record.
            if (item.Suggestion?.Value != value) item.Suggestion = new(value, SuggestionSource.Person, null, null, null, now);
        }, ct);
    }

    /// <summary>Marks an item as not an expense to track.</summary>
    public Task<string?> IgnoreAsync(string itemKey, CancellationToken ct = default) =>
        ChangeAsync(itemKey, item =>
        {
            item.State = ItemState.Ignored;
            item.Classification = null;
            item.ConfirmedBy = SuggestionSource.Person;
        }, ct);

    /// <summary>Puts an item back to be looked at again (rules and the categorizer run on it at the next check).</summary>
    public Task<string?> ResetAsync(string itemKey, CancellationToken ct = default) =>
        ChangeAsync(itemKey, item =>
        {
            item.State = ItemState.New;
            item.Classification = null;
            item.Suggestion = null;
            item.ConfirmedBy = null;
        }, ct);

    private async Task<string?> ChangeAsync(string itemKey, Action<OrderItem> change, CancellationToken ct)
    {
        if (ParseKey(itemKey) is not { } k) return $"'{itemKey}' isn't an item (they look like amazon:123-4567890-1234567#1).";
        var found = false;
        var orderFound = await store.UpdateAsync(k.OrderId, order =>
        {
            if (order.Items.FirstOrDefault(i => i.Id == k.ItemId) is { } item) { change(item); found = true; }
        }, ct);
        return !orderFound ? $"No order {k.OrderId}." : found ? null : $"Order {k.OrderId} has no item {k.ItemId}.";
    }

    private static IEnumerable<IGrouping<string, string>> Keys(IEnumerable<string> itemKeys) =>
        itemKeys.Select(ParseKey).OfType<(string OrderId, string ItemId)>().GroupBy(k => k.OrderId, k => k.ItemId);
}
