using System.Globalization;
using System.Text;

namespace StatementDownloader.Core;

// Receipts: one record per order, with its items, from stores such as Amazon. See
// docs/receipts/functional-spec.md. Statements are periodic documents; orders aren't, so they have
// their own records (receipts.json) and skip cycle learning and gaps.

public enum OrderStatus { Open, Charged, Cancelled, Refunded }

/// <summary>Where an item stands in classification (phase 2). Every item starts <see cref="New"/>.</summary>
public enum ItemState { New, Suggested, Confirmed, Ignored }

/// <summary>A charge to the payment card (Amazon charges each shipment separately).</summary>
public sealed record Charge(DateOnly Date, decimal Amount, string? Card = null);

/// <summary>Money given back on the order.</summary>
public sealed record Refund(DateOnly Date, decimal Amount, string? Card = null);

/// <summary>One line of an order.</summary>
public sealed class OrderItem
{
    /// <summary>"&lt;order number&gt;#&lt;line&gt;", stable across re-reads of the same invoice.</summary>
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Seller { get; set; }
    /// <summary>The store's product id (Amazon's ASIN), when shown.</summary>
    public string? ProductId { get; set; }
    public int Quantity { get; set; } = 1;
    public decimal UnitPrice { get; set; }
    public decimal LineTotal { get; set; }
    /// <summary>This item's share of the order's tax, shipping, discounts and refunds (<see cref="Allocation"/>).</summary>
    public decimal Tax { get; set; }
    public decimal Shipping { get; set; }
    public decimal Discount { get; set; }
    public decimal Refunded { get; set; }
    /// <summary>What the item cost in the end: line total plus its share of tax and shipping, less discounts and refunds.</summary>
    public decimal Amount => LineTotal + Tax + Shipping - Discount - Refunded;
    public ItemState State { get; set; }
    /// <summary>The confirmed classification (set when <see cref="State"/> is <see cref="ItemState.Confirmed"/>).</summary>
    public Classification? Classification { get; set; }
    /// <summary>The last suggestion from a rule or the categorizer, kept after confirming.</summary>
    public Suggestion? Suggestion { get; set; }
    /// <summary>Who confirmed it: a person, a rule (auto-confirm), or a confident categorizer suggestion.</summary>
    public SuggestionSource? ConfirmedBy { get; set; }
}

/// <summary>One purchase and everything known about it.</summary>
public sealed class OrderRecord
{
    /// <summary>"&lt;account id&gt;:&lt;order number&gt;".</summary>
    public string Id { get; set; } = "";
    public string AccountId { get; set; } = "";
    public string OrderNumber { get; set; } = "";
    public DateOnly OrderDate { get; set; }
    public decimal Subtotal { get; set; }
    public decimal Shipping { get; set; }
    /// <summary>Promotions and coupons, as a positive number.</summary>
    public decimal Discount { get; set; }
    public decimal Tax { get; set; }
    public decimal Total { get; set; }
    /// <summary>The payment card as shown, e.g. "Visa ending in 1234".</summary>
    public string? Card { get; set; }
    /// <summary>The job or PO name given at checkout (Home Depot Pro Xtra), e.g. the property it was for.</summary>
    public string? Job { get; set; }
    public List<Charge> Charges { get; set; } = [];
    public List<Refund> Refunds { get; set; } = [];
    public OrderStatus Status { get; set; }
    /// <summary>The filed invoice PDF; null when the order has none (e.g. cancelled before it was charged).</summary>
    public string? Path { get; set; }
    public string? Sha256 { get; set; }
    public DateTimeOffset FirstSeenUtc { get; set; }
    public DateTimeOffset LastReadUtc { get; set; }
    /// <summary>What the order list showed for it when last read; a change (shipped, returned) prompts a re-read.</summary>
    public string? ListSignature { get; set; }
    /// <summary>The last listing was recorded, but the items and receipt still need a detail read.</summary>
    public bool DetailsPending { get; set; }
    /// <summary>Found by a backfill (an older order), not a regular check.</summary>
    public bool Backfilled { get; set; }
    public List<OrderItem> Items { get; set; } = [];
    public decimal RefundTotal => Refunds.Sum(r => r.Amount);

    public static string MakeId(string accountId, string orderNumber) => $"{accountId}:{orderNumber}";
}

/// <summary>An item as read from the store, before it's recorded.</summary>
public sealed record FoundItem(string Title, string? Seller, int Quantity, decimal UnitPrice, string? ProductId = null);

/// <summary>An order a site read, with its invoice PDF in the work folder (if it has one).</summary>
public sealed record FoundOrder
{
    public required string OrderNumber { get; init; }
    public required DateOnly OrderDate { get; init; }
    public IReadOnlyList<FoundItem> Items { get; init; } = [];
    public decimal Subtotal { get; init; }
    public decimal Shipping { get; init; }
    public decimal Discount { get; init; }
    public decimal Tax { get; init; }
    public decimal Total { get; init; }
    public string? Card { get; init; }
    public string? Job { get; init; }
    public IReadOnlyList<Charge> Charges { get; init; } = [];
    public IReadOnlyList<Refund> Refunds { get; init; } = [];
    public bool Cancelled { get; init; }
    /// <summary>The site says it's been charged without listing the card charges (Amazon shows a final, not an estimated, total).</summary>
    public bool Charged { get; init; }
    public string? ListSignature { get; init; }
    public bool DetailsPending { get; init; }
    public string? InvoiceTempPath { get; init; }
}

/// <summary>What a site is told about an order already on record.</summary>
public sealed record KnownOrder(string OrderNumber, DateOnly OrderDate, OrderStatus Status, DateTimeOffset LastReadUtc, string? ListSignature, bool DetailsPending = false)
{
    public static KnownOrder From(OrderRecord o) => new(o.OrderNumber, o.OrderDate, o.Status, o.LastReadUtc, o.ListSignature, o.DetailsPending);
}

public static class Receipts
{
    /// <summary>Orders this young are re-read now and then, since refunds and late charges are common.</summary>
    public const int RecentDays = 60;
    /// <summary>How often a recent order is re-read when nothing on the order list changed.</summary>
    public const int RecentRereadDays = 7;
    /// <summary>Past this age, a change on the order list no longer prompts a re-read.</summary>
    public const int ChangeWatchDays = 180;

    /// <summary>
    /// Whether an order on record should be read again: it hasn't been charged yet, the order list
    /// shows something new for it (shipped, returned, refunded), or it's recent and hasn't been
    /// looked at for a week.
    /// </summary>
    public static bool NeedsReread(KnownOrder known, string? listSignature, DateOnly today, DateTimeOffset now,
        bool retryPendingDetails = false, bool watchForUpdates = true)
    {
        var age = today.DayNumber - known.OrderDate.DayNumber;
        var listChanged = listSignature is not null && known.ListSignature is not null && listSignature != known.ListSignature;
        if (known.DetailsPending) return retryPendingDetails || listChanged;
        if (known.Status == OrderStatus.Cancelled) return false;
        if (listChanged && age <= ChangeWatchDays) return true;
        if (!watchForUpdates) return false;
        // Not charged yet: read it each time until it is (but not forever, if it never shows a charge).
        if (known.Status == OrderStatus.Open) return age <= ChangeWatchDays;
        return age <= RecentDays && now - known.LastReadUtc >= TimeSpan.FromDays(RecentRereadDays);
    }

    public static OrderStatus StatusOf(FoundOrder o)
    {
        if (o.Cancelled) return OrderStatus.Cancelled;
        var refunded = o.Refunds.Sum(r => r.Amount);
        if (o.Total > 0 && refunded >= o.Total) return OrderStatus.Refunded;
        return o.Charges.Count > 0 || o.Charged ? OrderStatus.Charged : OrderStatus.Open;
    }
}

/// <summary>Splits an order's tax, shipping, discounts and refunds across its items.</summary>
public static class Allocation
{
    /// <summary>
    /// Gives each item its share, in proportion to its line total, rounded to cents. The cent left
    /// over by rounding goes to the largest item, so the shares always add up to the order's figures.
    /// </summary>
    public static void Apply(OrderRecord order)
    {
        var items = order.Items;
        if (items.Count == 0) return;
        var weights = items.Select(i => i.LineTotal).ToList();
        var tax = Split(order.Tax, weights);
        var shipping = Split(order.Shipping, weights);
        var discount = Split(order.Discount, weights);
        var refunded = Split(order.RefundTotal, weights);
        for (var i = 0; i < items.Count; i++)
        {
            items[i].Tax = tax[i];
            items[i].Shipping = shipping[i];
            items[i].Discount = discount[i];
            items[i].Refunded = refunded[i];
        }
    }

    /// <summary><paramref name="amount"/> in shares proportional to <paramref name="weights"/>, in cents, adding up exactly.</summary>
    public static IReadOnlyList<decimal> Split(decimal amount, IReadOnlyList<decimal> weights)
    {
        var n = weights.Count;
        if (n == 0) return [];
        // A return's lines are negative: they're weighed by size all the same.
        var total = weights.Sum(Math.Abs);
        var shares = new decimal[n];
        for (var i = 0; i < n; i++)
            shares[i] = total > 0
                ? Math.Round(amount * Math.Abs(weights[i]) / total, 2, MidpointRounding.ToEven)
                : Math.Round(amount / n, 2, MidpointRounding.ToEven);
        var largest = Enumerable.Range(0, n).MaxBy(i => Math.Abs(weights[i]));
        shares[largest] += amount - shares.Sum();
        return shares;
    }
}

public interface IReceiptStore
{
    Task<IReadOnlyList<OrderRecord>> GetAsync(string? accountId = null, CancellationToken ct = default);
    Task SaveAsync(OrderRecord order, CancellationToken ct = default);
    Task<TResult> MergeAsync<TResult>(string orderId, Func<OrderRecord?, Task<(OrderRecord Order, TResult Result)>> merge,
        CancellationToken ct = default);
    /// <summary>Changes one order as it is on file now (read and written under the file's lock). False when there's no such order.</summary>
    Task<bool> UpdateAsync(string orderId, Action<OrderRecord> change, CancellationToken ct = default);
}

public sealed class JsonReceiptStore(AppPaths paths) : IReceiptStore
{
    private string FilePath => paths.File("receipts.json");

    public async Task<IReadOnlyList<OrderRecord>> GetAsync(string? accountId = null, CancellationToken ct = default)
    {
        var all = await JsonFile.ReadAsync<List<OrderRecord>>(FilePath, ct) ?? [];
        return accountId is null ? all : all.Where(o => o.AccountId == accountId).OrderBy(o => o.OrderDate).ToList();
    }

    public Task SaveAsync(OrderRecord order, CancellationToken ct = default) =>
        MergeAsync(order.Id, _ => Task.FromResult((order, true)), ct);

    public Task<TResult> MergeAsync<TResult>(string orderId, Func<OrderRecord?, Task<(OrderRecord Order, TResult Result)>> merge,
        CancellationToken ct = default) =>
        WriteAsync(async all =>
        {
            var i = all.FindIndex(o => o.Id == orderId);
            var (order, result) = await merge(i >= 0 ? all[i] : null);
            if (i >= 0) all[i] = order; else all.Add(order);
            return result;
        }, ct);

    public Task<bool> UpdateAsync(string orderId, Action<OrderRecord> change, CancellationToken ct = default) =>
        WriteAsync(all =>
        {
            var order = all.FirstOrDefault(o => o.Id == orderId);
            if (order is null) return Task.FromResult(false);
            change(order);
            return Task.FromResult(true);
        }, ct);

    private async Task<TResult> WriteAsync<TResult>(Func<List<OrderRecord>, Task<TResult>> change, CancellationToken ct)
    {
        // The agent and the receipts CLI can write at the same time. Hold the same file lock
        // across the read, merge and write in either process.
        Directory.CreateDirectory(paths.DataDir);
        using var gate = await JsonFile.RetryAsync(() => Task.FromResult(
            new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)), ct);
        var all = await JsonFile.ReadAsync<List<OrderRecord>>(FilePath, ct) ?? [];
        var result = await change(all);
        await JsonFile.WriteAsync(FilePath, all, ct);
        return result;
    }
}

public enum ReceiptOutcome { Added, Updated, Unchanged }

/// <summary>Records orders a site read: files the invoice PDF, and adds the order or merges a re-read into it.</summary>
public sealed class ReceiptRecorder(string documentsRoot, IReceiptStore store)
{
    public Task<(ReceiptOutcome Outcome, OrderRecord Order)> RecordAsync(AccountConfig account, FoundOrder found, DateTimeOffset now, bool backfilled, CancellationToken ct = default)
    {
        var id = OrderRecord.MakeId(account.Id, found.OrderNumber);
        return store.MergeAsync(id, existing => MergeOrderAsync(id, existing, account, found, now, backfilled, ct), ct);
    }

    private async Task<(OrderRecord Order, (ReceiptOutcome Outcome, OrderRecord Order) Result)> MergeOrderAsync(
        string id, OrderRecord? existing, AccountConfig account, FoundOrder found, DateTimeOffset now, bool backfilled, CancellationToken ct)
    {
        var order = existing ?? new OrderRecord { Id = id, AccountId = account.Id, OrderNumber = found.OrderNumber, FirstSeenUtc = now, Backfilled = backfilled };
        var before = existing is null ? null : Fingerprint(existing);
        var wasPending = order.DetailsPending;
        order.DetailsPending = found.DetailsPending;
        order.ListSignature = found.ListSignature ?? order.ListSignature;

        // A failed detail refresh can confirm the new list signature, but must keep the last
        // complete amounts, items, payment information and PDF until a full read replaces them.
        if (found.DetailsPending && order.LastReadUtc != default)
            return (order, (wasPending ? ReceiptOutcome.Unchanged : ReceiptOutcome.Updated, order));

        order.OrderDate = found.OrderDate;
        order.Subtotal = found.Subtotal;
        order.Shipping = found.Shipping;
        order.Discount = found.Discount;
        order.Tax = found.Tax;
        order.Total = found.Total;
        order.Card = found.Card ?? order.Card;
        order.Job = found.Job ?? order.Job;
        order.Charges = [.. found.Charges];
        // A refund the site shows without a date keeps the date it was first seen.
        var earlier = order.Refunds.ToList();
        order.Refunds = found.Refunds.Select(r =>
        {
            if (r.Date != default) return r;
            var seen = earlier.FirstOrDefault(e => e.Amount == r.Amount);
            if (seen is not null) earlier.Remove(seen);
            return r with { Date = seen?.Date ?? DateOnly.FromDateTime(now.LocalDateTime) };
        }).ToList();
        order.Status = Receipts.StatusOf(found);
        if (!found.DetailsPending) order.LastReadUtc = now;
        MergeItems(order, found, existing is null);
        Allocation.Apply(order);

        if (found.InvoiceTempPath is { } temp && File.Exists(temp))
            await FileInvoiceAsync(account, order, temp, now, changed: existing is null || Fingerprint(order) != before, ct);

        var outcome = existing is null ? ReceiptOutcome.Added
            : wasPending == order.DetailsPending && Fingerprint(order) == before ? ReceiptOutcome.Unchanged : ReceiptOutcome.Updated;
        return (order, (outcome, order));
    }

    private static void MergeItems(OrderRecord order, FoundOrder found, bool newOrder)
    {
        // Retailers currently give us product data, not stable line IDs. Carry state forward
        // only when a product identifies exactly one line in each version.
        static (string? ProductId, string? Title, string? Seller) Identity(string? productId, string title, string? seller) =>
            string.IsNullOrWhiteSpace(productId) ? (null, title.Trim(), seller?.Trim()) : (productId.Trim(), null, seller?.Trim());

        var old = order.Items.GroupBy(i => Identity(i.ProductId, i.Title, i.Seller))
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
        var repeated = found.Items.GroupBy(i => Identity(i.ProductId, i.Title, i.Seller))
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();

        order.Items = found.Items.Select((f, n) =>
        {
            var key = Identity(f.ProductId, f.Title, f.Seller);
            var item = repeated.Contains(key) ? null : old.GetValueOrDefault(key);
            // Keep existing keys for matched lines. Never reuse a removed line's key on a refresh:
            // a browser tab or categorizer may still have a pending decision for that key.
            item ??= new OrderItem { Id = newOrder ? $"{order.OrderNumber}#{n + 1}" : $"{order.OrderNumber}#{Guid.NewGuid():N}" };
            item.Title = f.Title;
            item.Seller = f.Seller;
            item.ProductId = f.ProductId;
            item.Quantity = Math.Max(1, f.Quantity);
            item.UnitPrice = f.UnitPrice;
            item.LineTotal = f.UnitPrice * item.Quantity;
            return item;
        }).ToList();
    }

    /// <summary>
    /// Saves the invoice as the account's file for the order. A printed invoice differs byte for byte
    /// every time it's printed, so the bytes don't say whether it changed; the order does. When a
    /// re-read finds the order changed (a refund, another charge), the earlier invoice is kept beside
    /// the new one, marked superseded; otherwise the file on record stays as it is.
    /// </summary>
    /// <param name="changed">The order is new, or a re-read found something new on it.</param>
    private async Task FileInvoiceAsync(AccountConfig account, OrderRecord order, string temp, DateTimeOffset now, bool changed, CancellationToken ct)
    {
        var hash = await DocumentFiler.HashAsync(temp, ct);
        if (order.Path is not null && File.Exists(order.Path) && (order.Sha256 == hash || !changed)) { File.Delete(temp); return; }

        if (order.Path is { } oldPath && File.Exists(oldPath))
        {
            var stem = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(oldPath)!, System.IO.Path.GetFileNameWithoutExtension(oldPath));
            var superseded = $"{stem} (superseded {now:yyyy-MM-dd}){System.IO.Path.GetExtension(oldPath)}";
            for (var n = 2; File.Exists(superseded); n++)
                superseded = $"{stem} (superseded {now:yyyy-MM-dd} {n}){System.IO.Path.GetExtension(oldPath)}";
            File.Move(oldPath, superseded);
            File.Move(temp, oldPath);
            order.Sha256 = hash;
            return;
        }

        var doc = new FoundDocument { TempPath = temp, DocumentDate = order.OrderDate, StatementNumber = order.OrderNumber, Amount = order.Total };
        var filer = new DocumentFiler(documentsRoot);
        // A file already named for this order (its number is in the name) is this order's invoice,
        // from before it was on record here: it's replaced, not kept beside as a "(2)".
        var target = filer.TargetPath(account, doc);
        if (File.Exists(target) && System.IO.Path.GetFileName(target).Contains(order.OrderNumber, StringComparison.Ordinal))
        {
            File.Move(temp, target, overwrite: true);
            order.Path = target;
            order.Sha256 = hash;
            return;
        }
        var filed = await filer.FileAsync(account, doc, ct);
        order.Path = filed.Path;
        order.Sha256 = filed.Sha256;
    }

    /// <summary>The figures a re-read can change; equal fingerprints mean nothing new was learned.</summary>
    private static string Fingerprint(OrderRecord o) => string.Join("|",
        o.Status, o.Total, o.Tax, o.Shipping, o.Discount, o.Card, o.Job,
        string.Join(";", o.Charges.Select(c => $"{c.Date}:{c.Amount}")),
        string.Join(";", o.Refunds.Select(r => $"{r.Date}:{r.Amount}")),
        string.Join(";", o.Items.Select(i => $"{i.Title}:{i.Quantity}:{i.UnitPrice}")));
}

/// <summary>Orders as a spreadsheet: one row per item, with its share of tax, shipping, discounts and refunds.</summary>
public static class ReceiptCsv
{
    public static readonly string[] Columns =
        ["Account", "Order", "Order date", "Status", "Card", "Job", "Title", "Seller", "Quantity", "Unit price", "Line total", "Tax", "Shipping", "Discount", "Refunded", "Amount",
         "Review", "Purpose", "Entity", "Category", "File"];

    public static string Write(IEnumerable<OrderRecord> orders, Func<string, string>? accountName = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", Columns));
        static string M(decimal v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        foreach (var o in orders.OrderBy(o => o.OrderDate).ThenBy(o => o.OrderNumber, StringComparer.Ordinal))
        {
            var account = accountName?.Invoke(o.AccountId) ?? o.AccountId;
            var file = o.Path is null ? "" : System.IO.Path.GetFileName(o.Path);
            if (o.Items.Count == 0)
            {
                Row(sb, account, o.OrderNumber, o.OrderDate.ToString("yyyy-MM-dd"), Word(o.Status), o.Card ?? "", o.Job ?? "", "", "", "", "", M(o.Subtotal), M(o.Tax), M(o.Shipping), M(o.Discount), M(o.RefundTotal), M(o.Total - o.RefundTotal), "", "", "", "", file);
                continue;
            }
            foreach (var i in o.Items)
            {
                // The confirmed classification, or else the suggestion still waiting for review.
                var c = i.Classification ?? (i.State == ItemState.Suggested ? i.Suggestion?.Value : null);
                Row(sb, account, o.OrderNumber, o.OrderDate.ToString("yyyy-MM-dd"), Word(o.Status), o.Card ?? "", o.Job ?? "", i.Title, i.Seller ?? "",
                    i.Quantity.ToString(CultureInfo.InvariantCulture), M(i.UnitPrice), M(i.LineTotal), M(i.Tax), M(i.Shipping), M(i.Discount), M(i.Refunded), M(i.Amount),
                    i.State.ToString().ToLowerInvariant(), c?.Purpose.ToString().ToLowerInvariant() ?? "", c?.Entity ?? "", c?.Category ?? "", file);
            }
        }
        return sb.ToString();
    }

    private static string Word(OrderStatus s) => s.ToString().ToLowerInvariant();

    private static void Row(StringBuilder sb, params string[] cells) => sb.AppendLine(string.Join(",", cells.Select(Escape)));

    /// <summary>Quotes a cell when needed, and defuses cells a spreadsheet would run as a formula.</summary>
    public static string Escape(string cell)
    {
        if (cell.Length > 0 && "=+-@\t\r".Contains(cell[0]) && !decimal.TryParse(cell, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
            cell = "'" + cell;
        return cell.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + cell.Replace("\"", "\"\"") + "\"" : cell;
    }
}
