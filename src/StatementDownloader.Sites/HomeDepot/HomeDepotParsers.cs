using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using StatementDownloader.Core;
using StatementDownloader.Sites.Amazon;

namespace StatementDownloader.Sites.HomeDepot;

/// <summary>A Purchase History row: its link to Order Details and the row's text.</summary>
public sealed record HdRow(string Href, string Text, bool Loading = false);

/// <summary>A purchase as the Purchase History table lists it (an online order's rows put together, see <see cref="HomeDepotParsers.Group"/>).</summary>
/// <param name="Key">The number SD records it under: the receipt or order number.</param>
/// <param name="Number">Home Depot's receipt or order number: five digits, a hyphen and five digits in a store, or an alphanumeric number online.</param>
/// <param name="Charges">An online order's charges (its positive rows); empty for a store receipt, paid at the till.</param>
/// <param name="Refunds">An online order's returns and refunds (its negative rows).</param>
public sealed record HdListed(string Key, string Number, DateOnly Date, decimal? Total, string? Job, string Href, string Signature)
{
    public IReadOnlyList<Charge> Charges { get; init; } = [];
    public IReadOnlyList<Refund> Refunds { get; init; } = [];
    public bool TotalsComplete { get; init; } = true;
    /// <summary>The Purchase History page the row is on. Its link only opens from that page (it counts rows from the page's top).</summary>
    public int Page { get; init; } = 1;
    public bool Online => !HomeDepotParsers.IsStoreReceipt(Number);
}

/// <summary>The Order Details page as the browser reads it.</summary>
public sealed record HdDetails
{
    public string? Heading { get; init; }
    public string? Date { get; init; }
    public string? Total { get; init; }
    /// <summary>The card's picture name and the digits after it, e.g. "visa-card - 1066".</summary>
    public string? Payment { get; init; }
    public string? Job { get; init; }
    public List<HdItem> Items { get; init; } = [];
    /// <summary>The summary's lines in order: "Subtotal:", "$14.88", "ProXtra Savings:", "-$5.10", …</summary>
    public List<string> Summary { get; init; } = [];
    public string? Status { get; init; }
}

/// <param name="Prices">The amounts shown with the item: what was paid first, then the regular price.</param>
public sealed record HdItem(string Title, string? Href, string? Quantity, List<string> Prices);

/// <summary>Reads Home Depot's Purchase History and Order Details pages. Pure functions, tested with made-up samples.</summary>
public static class HomeDepotParsers
{
    private static readonly Regex StoreReceipt = new(@"^\d{5}-\d{5}$");

    public static bool IsStoreReceipt(string number) => StoreReceipt.IsMatch(number);

    /// <summary>
    /// The number printed on a store receipt: "6986 00052 03914 06/07/26" is store 6986, register
    /// 00052, transaction 03914. Home Depot's links and Order Details can show it rewritten (a
    /// transaction number starting with 0 has been shown as "39140"); the printed one is the real one.
    /// </summary>
    public static string? PrintedReceiptNumber(string receiptText, DateOnly date) =>
        Regex.Matches(receiptText, @"\b\d{4}\s+(\d{5})\s+(\d{5})\s+(\d{2}/\d{2}/\d{2})\b")
            .Where(m => DateOnly.TryParseExact(m.Groups[3].Value, "MM/dd/yy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d == date)
            .Select(m => $"{m.Groups[1].Value}-{m.Groups[2].Value}")
            .FirstOrDefault();

    /// <summary>
    /// Two numbers for the same store receipt, one of them rewritten by Home Depot: the same register,
    /// and the same transaction digits apart from leading and trailing zeros ("03914" and "39140").
    /// </summary>
    public static bool SameStoreReceipt(string a, string b) =>
        IsStoreReceipt(a) && IsStoreReceipt(b) && a[..5] == b[..5] && a[6..].Trim('0') == b[6..].Trim('0');

    /// <summary>
    /// The number to record a purchase under: an already-recorded store receipt from the same day whose
    /// number Home Depot has since rewritten keeps its record, so it isn't recorded twice.
    /// </summary>
    public static string RecordKey(HdListed listed, IEnumerable<KnownOrder> known)
    {
        if (listed.Online) return listed.Key;
        var sameDay = known.Where(k => k.OrderDate == listed.Date).ToList();
        if (sameDay.Any(k => k.OrderNumber == listed.Key)) return listed.Key;
        return sameDay.FirstOrDefault(k => SameStoreReceipt(k.OrderNumber, listed.Key))?.OrderNumber ?? listed.Key;
    }

    public static Regex DetailsError { get; } = new(@"(?:Oops!+\s*)?Something went wrong\b", RegexOptions.IgnoreCase);

    public static bool SameHistoryPurchase(string original, string current)
    {
        var expected = Query(original);
        var actual = Query(current);
        return expected.GetValueOrDefault("orderNumber") is { Length: > 0 } number && number != "undefined"
            && expected.GetValueOrDefault("salesDate") is { Length: > 0 } date
            && actual.GetValueOrDefault("orderNumber") == number && actual.GetValueOrDefault("salesDate") == date
            && expected.GetValueOrDefault("transactionType") == actual.GetValueOrDefault("transactionType");
    }

    // Some compact cards show the receipt number in the card, but still put "undefined" in the link.
    public static bool MatchesHistoryCard(HdListed listed, HdRow row) =>
        ParseRow(row) is { } current && current.Number == listed.Number
        && (listed.Online || current.Date == listed.Date);

    /// <summary>
    /// Puts an online order's rows together. Purchase History lists an online order once for each
    /// money movement (the order, each return, a later charge), and each row opens the same order:
    /// it's one purchase, with those rows as its charges and refunds, like an Amazon order. A store
    /// receipt (a return at the till has its own receipt) stays as it is.
    /// </summary>
    public static IReadOnlyList<HdListed> Group(IEnumerable<HdListed> rows)
    {
        var result = new List<HdListed>();
        foreach (var g in rows.GroupBy(r => r.Online ? r.Number : r.Number + "|" + r.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "|" + r.Total))
        {
            var list = g.OrderBy(r => r.Date).ThenBy(r => r.Total).ToList();
            if (!list[0].Online) { result.Add(list[0]); continue; }
            // Its details open from a page-1 row (older pages' rows don't open in every session).
            var first = list.OrderBy(r => r.Page).ThenBy(r => r.Total >= 0 ? 0 : 1).ThenBy(r => r.Date).First();
            var basis = string.Join(";", list.Select(r => FormattableString.Invariant($"{r.Date:yyyyMMdd}:{r.Total}")));
            result.Add(first with
            {
                Date = list[0].Date,
                Job = list.Select(r => r.Job).FirstOrDefault(j => j is not null),
                TotalsComplete = list.All(r => r.Total is not null),
                Signature = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(basis)))[..16],
                Charges = [.. list.Where(r => r.Total > 0).Select(r => new Charge(r.Date, r.Total!.Value))],
                Refunds = [.. list.Where(r => r.Total < 0).Select(r => new Refund(r.Date, -r.Total!.Value))],
            });
        }
        return result;
    }

    /// <summary>One row of the Purchase History table, or null when it isn't one.</summary>
    public static HdListed? ParseRow(HdRow row)
    {
        var q = Query(row.Href);
        var number = q.GetValueOrDefault("orderNumber");
        if (string.IsNullOrWhiteSpace(number) || number == "undefined")
            number = Regex.Match(row.Text, @"#\s*([A-Z0-9-]{6,})") is { Success: true } m ? m.Groups[1].Value : null;
        if (number is null) return null;
        DateOnly? date = DateOnly.TryParseExact(q.GetValueOrDefault("salesDate") ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d
            : Regex.Match(row.Text, @"\b(\d{2}/\d{2}/\d{2})\b") is { Success: true } dm && DateOnly.TryParseExact(dm.Value, "MM/dd/yy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d2) ? d2 : null;
        if (date is null) return null;
        var amounts = Regex.Matches(row.Text, @"-?\$\s?-?[\d,]+\.\d{2}");
        decimal? total = amounts.Count > 0 ? AmazonParsers.ParseMoney(amounts[^1].Value) : null;
        var job = CleanJob(q.GetValueOrDefault("POJobName"));
        var signature = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{total}|{q.GetValueOrDefault("transactionType")}"))))[..16];
        return new(number, number, date.Value, total, job, row.Href, signature) { TotalsComplete = !row.Loading };
    }

    /// <summary>The facts available without opening Order Details. Online totals are gross of refunds.</summary>
    public static FoundOrder? FromHistory(HdListed listed)
    {
        if (listed.Total is not { } total || !listed.TotalsComplete) return null;
        return new FoundOrder
        {
            OrderNumber = listed.Key, OrderDate = listed.Date, Job = listed.Job,
            Total = listed.Online ? listed.Charges.Sum(c => c.Amount) : total,
            Charges = listed.Charges, Refunds = listed.Refunds,
            Charged = !listed.Online || listed.Charges.Count > 0,
            ListSignature = listed.Signature, DetailsPending = true,
        };
    }

    /// <summary>
    /// The Order Details page. The summary's negative lines are savings (ProXtra, coupons); tax is
    /// tax; any other positive line (delivery, fees) counts with shipping. Null when it shows no
    /// items and no total.
    /// </summary>
    public static FoundOrder? ParseDetails(HdDetails d, HdListed listed)
    {
        var rows = Pairs(d.Summary);
        decimal? subtotal = null, total = null;
        decimal shipping = 0, tax = 0, discount = 0;
        foreach (var (label, amount) in rows)
        {
            if (Regex.IsMatch(label, @"^Sub ?total", RegexOptions.IgnoreCase)) subtotal = amount;
            else if (Regex.IsMatch(label, @"^(Order )?Total", RegexOptions.IgnoreCase)) total = amount;
            else if (Regex.IsMatch(label, @"\btax\b", RegexOptions.IgnoreCase)) tax += amount;
            else if (Regex.IsMatch(label, @"Gift Card|Store Credit", RegexOptions.IgnoreCase)) { }
            // Savings are negative on a purchase; on a return everything is negative, so go by the name too.
            else if (amount < 0 && !(subtotal < 0) || Regex.IsMatch(label, @"Saving|Discount|Coupon|Promo|Off\b", RegexOptions.IgnoreCase)) discount += -amount;
            else shipping += amount;
        }
        total ??= d.Total is { } t ? AmazonParsers.ParseMoney(t) : listed.Total;
        // The subtotal is usually already after savings ("ProXtra Savings" says how much was saved):
        // when it adds up without them, they were for information only.
        if (subtotal is { } st0 && total is { } tt0 && st0 + shipping + tax == tt0) discount = 0;

        var raw = d.Items.Select(i => (
            Title: Regex.Replace(i.Title, @"\s+", " ").Trim(),
            Id: i.Href is { } h && Regex.Match(h, @"/(\d{6,})(?:[/?#]|$)") is { Success: true } m ? m.Groups[1].Value : null,
            Qty: Regex.Match(i.Quantity ?? "", @"-?\d+") is { Success: true } q && int.TryParse(q.Value, out var n) && n != 0 ? Math.Abs(n) : 1,
            Price: i.Prices.Select(p => AmazonParsers.ParseMoney(p)).FirstOrDefault(p => p is not null)))
            .Where(i => i.Price is not null && i.Title.Length > 0)
            .ToList();
        if (raw.Count == 0 && total is null) return null;

        // Whether an item's amount is for one or for all of them: whichever adds up to the subtotal.
        var asLines = raw.Sum(i => i.Price!.Value);
        var perUnit = !(subtotal is { } s && asLines == s && raw.Any(i => i.Qty > 1));
        var items = raw.Select(i => new FoundItem(i.Title, "The Home Depot", i.Qty,
            perUnit ? i.Price!.Value : Math.Round(i.Price!.Value / i.Qty, 2), i.Id)).ToList();

        // An online order's subtotal is at regular prices, with "ProXtra Savings" taken off after it;
        // the items show the prices paid. When the prices paid add up to the total, they're the
        // subtotal, and the savings are already in them.
        var paid = items.Sum(i => i.UnitPrice * i.Quantity);
        if (discount != 0 && total is { } tt1 && items.Count > 0 && paid + shipping + tax == tt1)
        {
            subtotal = paid;
            discount = 0;
        }

        // "visa-card - 1066" or "VISA - 1066": the card's name from its picture, and its last four digits.
        var card = d.Payment is { } pay && Regex.Match(pay.Trim(), @"^([A-Za-z]+)(?:[- ]card)?\b.*?(\d{4})\s*$", RegexOptions.IgnoreCase) is { Success: true } c
            ? $"{CultureInfo.InvariantCulture.TextInfo.ToTitleCase(c.Groups[1].Value.ToLowerInvariant())} ending in {c.Groups[2].Value}"
            : d.Payment is { } p2 && Regex.Match(p2, @"(\d{4})\s*$") is { Success: true } c2 ? $"Card ending in {c2.Groups[1].Value}" : null;
        var date = d.Date is { } ds && AmazonParsers.ParseDate(Regex.Match(ds, @"[A-Z][a-z]+\.? \d{1,2}, \d{4}").Value) is { } pd ? pd : listed.Date;
        return new FoundOrder
        {
            OrderNumber = listed.Key,
            OrderDate = date,
            Items = items,
            Subtotal = subtotal ?? items.Sum(i => i.UnitPrice * i.Quantity),
            Shipping = shipping,
            Discount = discount,
            Tax = tax,
            Total = total ?? 0,
            Card = card,
            // The row's job name is Home Depot's own field; the page's can pick up the order number online.
            Job = listed.Job ?? (CleanJob(d.Job) is { } j && j != listed.Number && !Regex.IsMatch(j, @"^[A-Z]{2}\d{8}$") ? j : null),
            Charges = listed.Charges,
            Refunds = listed.Refunds,
            // Store receipts are paid at the till; an online order's rows are its charges.
            Charged = !listed.Online || listed.Charges.Count > 0,
            Cancelled = d.Status is { } st && Regex.IsMatch(st, @"\bCancell?ed\b", RegexOptions.IgnoreCase) && items.Count == 0,
            ListSignature = listed.Signature,
        };
    }

    /// <summary>"Label:" lines each followed by an amount.</summary>
    public static IReadOnlyList<(string Label, decimal Amount)> Pairs(IReadOnlyList<string> lines)
    {
        var pairs = new List<(string, decimal)>();
        for (var i = 0; i < lines.Count - 1; i++)
        {
            var label = lines[i].Trim();
            if (!label.EndsWith(':')) continue;
            if (AmazonParsers.ParseMoney(lines[i + 1]) is { } amount && Regex.IsMatch(lines[i + 1], @"\$")) { pairs.Add((label.TrimEnd(':').Trim(), amount)); i++; }
        }
        return pairs;
    }

    /// <summary>The job name, or null for none ("0", "Add PO/Job Name").</summary>
    public static string? CleanJob(string? job)
    {
        if (string.IsNullOrWhiteSpace(job)) return null;
        job = job.Trim();
        return job == "0" || job.StartsWith("Add PO", StringComparison.OrdinalIgnoreCase) ? null : job;
    }

    private static Dictionary<string, string> Query(string href)
    {
        var i = href.IndexOf('?');
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (i < 0) return result;
        foreach (var part in href[(i + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            result[Uri.UnescapeDataString(kv[0])] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "";
        }
        return result;
    }
}
