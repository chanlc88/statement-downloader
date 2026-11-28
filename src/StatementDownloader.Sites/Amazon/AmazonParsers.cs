using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using StatementDownloader.Core;

namespace StatementDownloader.Sites.Amazon;

/// <summary>An order as the Your Orders list shows it.</summary>
public sealed record ListedOrder(string OrderNumber, DateOnly OrderDate, decimal? Total, bool Cancelled, string Signature);

/// <summary>
/// What the order summary page (Amazon's print view, 2026) shows, read from its labelled parts
/// (<c>data-component</c> attributes) by the browser: the text of each part, not yet interpreted.
/// </summary>
public sealed record InvoiceData
{
    public string? OrderId { get; init; }
    public string? OrderDate { get; init; }
    /// <summary>The Order Summary rows in order: "Item(s) Subtotal:" "$58.98", "Free Shipping:" "-$1.00", …</summary>
    public List<SummaryRow> Summary { get; init; } = [];
    /// <summary>The payment method box, e.g. "Payment method Prime Visa •••• 1234 Earns 5% back…".</summary>
    public string? Payment { get; init; }
    public List<InvoiceItem> Items { get; init; } = [];
    /// <summary>The cancellation notice, when the order (or part of it) was cancelled.</summary>
    public string? Cancelled { get; init; }
}

public sealed record SummaryRow(string Label, string Amount);

/// <param name="Href">The title's link, "/dp/&lt;ASIN&gt;?…".</param>
/// <param name="Quantity">The badge on the picture; absent for one.</param>
/// <param name="Status">The status of the shipment the item is in ("Delivered November 24", "Refunded"…).</param>
public sealed record InvoiceItem(string Title, string? Href, string? Seller, string? Quantity, string? Price, string? Status);

/// <summary>
/// Reads Amazon's pages: the order list and old-style invoices from their text (as the browser
/// renders it), the current order summary from its labelled parts. Pure functions, tested with
/// made-up samples.
/// </summary>
public static partial class AmazonParsers
{
    private const string DatePattern = @"[A-Z][a-z]+\.? \d{1,2}, \d{4}";
    private const string Money = @"-?\$\s?[\d,]+\.\d{2}";

    /// <summary>
    /// The order summary page. Rows above the grand total: the item subtotal, shipping, tax, and
    /// any negative row is a discount (Free Shipping, Subscribe &amp; Save, coupons, multibuy).
    /// "Estimated Grand Total" means it isn't charged yet. Rows below it (temporary holds, FSA/HSA
    /// eligible) are notes, not money. Gift cards and points are ways of paying, not discounts.
    /// Null when the page isn't this order's, or shows no items.
    /// </summary>
    public static FoundOrder? ParseInvoiceData(InvoiceData d, string expectedOrder, ListedOrder? listed = null)
    {
        if (d.OrderId is { Length: > 0 } id && !id.Contains(expectedOrder, StringComparison.Ordinal)) return null;
        var date = (d.OrderDate is { } od ? Match(od, $"({DatePattern})") is { } p ? ParseDate(p) : null : null) ?? listed?.OrderDate;
        if (date is null) return null;

        var items = new List<FoundItem>();
        foreach (var i in d.Items)
        {
            if (ParseMoney(i.Price ?? "") is not { } price || string.IsNullOrWhiteSpace(i.Title)) continue;
            var qty = int.TryParse(Regex.Match(i.Quantity ?? "", @"\d+").Value, NumberStyles.None, CultureInfo.InvariantCulture, out var q) && q > 0 ? q : 1;
            var seller = i.Seller is { } s ? Regex.Replace(s, @"^\s*Sold by\s*:?\s*", "", RegexOptions.IgnoreCase).Trim() : null;
            var asin = i.Href is { } h && Regex.Match(h, @"/(?:dp|gp/product)/([A-Z0-9]{10})") is { Success: true } a ? a.Groups[1].Value : null;
            items.Add(new FoundItem(Regex.Replace(i.Title, @"\s+", " ").Trim(), string.IsNullOrEmpty(seller) ? null : seller, qty, price, asin));
        }
        if (items.Count == 0 && string.IsNullOrWhiteSpace(d.Cancelled)) return null;

        decimal? subtotal = null, total = null;
        decimal shipping = 0, tax = 0, discount = 0, refunded = 0, paidOtherwise = 0;
        var charged = true;
        foreach (var row in d.Summary)
        {
            var label = Regex.Replace(row.Label, @"\s+", " ").Trim();
            if (ParseMoney(row.Amount) is not { } amount) continue;
            if (Regex.IsMatch(label, @"Grand Total", RegexOptions.IgnoreCase))
            {
                total = amount;
                charged = !label.StartsWith("Estimated", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (Regex.IsMatch(label, @"Refund", RegexOptions.IgnoreCase)) { refunded += Math.Abs(amount); continue; }
            if (total is not null) continue;   // notes below the total
            if (Regex.IsMatch(label, @"Item\(s\) Subtotal", RegexOptions.IgnoreCase)) subtotal = amount;
            else if (Regex.IsMatch(label, @"Total before tax", RegexOptions.IgnoreCase)) { }
            else if (Regex.IsMatch(label, @"\btax\b", RegexOptions.IgnoreCase)) tax += amount;
            // Paid with a gift card or points: the grand total is what's left for the card, so this
            // is added back to give what the order cost.
            else if (Regex.IsMatch(label, @"Gift Card|Reward|Points|Promotional balance", RegexOptions.IgnoreCase)) paidOtherwise += Math.Abs(amount);
            else if (amount < 0) discount += -amount;
            // Shipping, and every other charge on the order: fees (e-waste recycling, bags), gift wrap.
            else shipping += amount;
        }

        var pay = Regex.Replace(d.Payment ?? "", @"^\s*Payment methods?\s*", "", RegexOptions.IgnoreCase);
        var card = Regex.Match(pay, @"([A-Z][A-Za-z.&' ]{1,30}?)\s*(?:[•*·]{2,}|ending in)\s*(\d{4})") is { Success: true } c
            ? $"{c.Groups[1].Value.Trim()} ending in {c.Groups[2].Value}"
            : null;
        var cancelled = !string.IsNullOrWhiteSpace(d.Cancelled) && items.Count == 0 || listed?.Cancelled == true && (total ?? 0) == 0;
        return new FoundOrder
        {
            OrderNumber = expectedOrder,
            OrderDate = date.Value,
            Items = items,
            Subtotal = subtotal ?? items.Sum(i => i.UnitPrice * i.Quantity),
            Shipping = shipping,
            Discount = discount,
            Tax = tax,
            Total = (total ?? listed?.Total ?? 0) + paidOtherwise,
            Card = card,
            Charged = charged && !cancelled,
            // The page doesn't say when a refund was made: the date it was first seen is used.
            Refunds = refunded > 0 ? [new Refund(default, refunded, card)] : [],
            Cancelled = cancelled,
            ListSignature = listed?.Signature,
        };
    }

    [GeneratedRegex(@"\b(\d{3}-\d{7}-\d{7}|D\d{2}-\d{7}-\d{7})\b")]
    private static partial Regex OrderNumberRx();

    /// <summary>One order card from the Your Orders list, or null if the text isn't one.</summary>
    public static ListedOrder? ParseCard(string text)
    {
        var number = Match(text, @"Order\s*#\s*([A-Z0-9]{3}-\d{7}-\d{7})") ?? (OrderNumberRx().Match(text) is { Success: true } m ? m.Groups[1].Value : null);
        if (number is null) return null;
        var placed = Match(text, $@"Order placed\s*:?\s*({DatePattern})");
        if (placed is null || ParseDate(placed) is not { } date) return null;
        var total = Match(text, $@"\bTotal\s*:?\s*({Money})") is { } t ? ParseMoney(t) : null;
        var cancelled = Regex.IsMatch(text, @"\bCancell?ed\b", RegexOptions.IgnoreCase);
        return new(number, date, total, cancelled, Signature(text, total));
    }

    /// <summary>
    /// What the card says about the order's progress, as a short stable string: the status words it
    /// shows (shipped, delivered, return, refund…) and the total. "Arriving tomorrow" turning into
    /// "Arriving today" doesn't change it; a return or a refund does.
    /// </summary>
    public static string Signature(string text, decimal? total)
    {
        var words = Regex.Matches(text, @"\b(Delivered|Shipped|Arriving|Return(?:ed| started| complete| in progress)?|Refund(?:ed| issued)?|Cancell?ed|Replacement|Undeliverable|Not yet shipped|Preparing for shipment)\b", RegexOptions.IgnoreCase)
            .Select(m => m.Value.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal);
        var basis = string.Join(",", words) + "|" + total?.ToString(CultureInfo.InvariantCulture);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(basis)))[..16];
    }

    /// <summary>
    /// The printable invoice ("Final Details for Order #…"): items, totals, payment card, charges and
    /// refunds. Null when the text isn't an invoice for <paramref name="expectedOrder"/>.
    /// </summary>
    public static FoundOrder? ParseInvoice(string text, string expectedOrder, ListedOrder? listed = null)
    {
        text = text.Replace("\r", "").Replace(' ', ' ');
        if (!text.Contains(expectedOrder, StringComparison.Ordinal)) return null;
        var date = (Match(text, $@"Order Placed\s*:?\s*({DatePattern})") is { } p ? ParseDate(p) : null) ?? listed?.OrderDate;
        if (date is null) return null;

        // The totals are in the payment summary at the end; read from there when it's marked.
        var summaryAt = LastIndex(text, "Payment information", "Payment Information", "Order Summary", "Item(s) Subtotal");
        var summary = summaryAt >= 0 ? text[summaryAt..] : text;

        var subtotal = Amount(summary, @"Item\(s\) Subtotal");
        var shipping = Amount(summary, @"Shipping\s*&(?:amp;)?\s*Handling");
        var tax = Amount(summary, @"(?:Estimated tax to be collected|Total tax|Sales Tax|Tax Collected)");
        var total = Amount(summary, @"Grand Total") ?? Amount(text, @"Order Total") ?? listed?.Total ?? 0;
        var discount = Regex.Matches(summary, $@"(?:Promotion(?:s)? Applied|Your Coupon Savings|Coupon Savings|Subscribe\s*&\s*Save|Discount)\s*:?\s*({Money})", RegexOptions.IgnoreCase)
            .Sum(m => Math.Abs(ParseMoney(m.Groups[1].Value) ?? 0));

        var items = ParseItems(text);
        var itemSum = items.Sum(i => i.UnitPrice * i.Quantity);
        subtotal ??= itemSum;
        // No tax line: whatever the total has beyond items, shipping and discounts is tax.
        tax ??= Math.Max(0, total - subtotal.Value - (shipping ?? 0) + discount);

        var (charges, refunds) = ParseTransactions(text);
        var card = Match(text, @"((?:Visa|Mastercard|MasterCard|American Express|Amex|Discover|JCB|Amazon (?:Store|Business) Card|Prime Visa|[A-Z][A-Za-z ]{1,30}?)\s*(?:\|\s*Last digits:|ending in)\s*\d{4})") is { } c
            ? Regex.Replace(c, @"\s*\|\s*Last digits:\s*", " ending in ").Trim()
            : charges.FirstOrDefault()?.Card;

        return new FoundOrder
        {
            OrderNumber = expectedOrder,
            OrderDate = date.Value,
            Items = items,
            Subtotal = subtotal.Value,
            Shipping = shipping ?? 0,
            Discount = discount,
            Tax = tax.Value,
            Total = total,
            Card = card,
            Charges = charges,
            Refunds = refunds,
            Cancelled = listed?.Cancelled == true || Regex.IsMatch(text, @"\bThis order (?:has been|was) cancell?ed\b", RegexOptions.IgnoreCase),
            ListSignature = listed?.Signature,
        };
    }

    /// <summary>
    /// "1 of: Title" … "Sold by: Seller" … "$8.97" blocks. A title can run over several lines; the
    /// price is the first amount after it.
    /// </summary>
    public static IReadOnlyList<FoundItem> ParseItems(string text)
    {
        var lines = text.Split('\n').Select(l => l.Trim()).ToList();
        var items = new List<FoundItem>();
        for (var i = 0; i < lines.Count; i++)
        {
            var head = Regex.Match(lines[i], @"^(\d+)\s+of\s*:\s*(.+)$", RegexOptions.IgnoreCase);
            if (!head.Success) continue;
            var qty = int.Parse(head.Groups[1].Value, CultureInfo.InvariantCulture);
            var title = new StringBuilder(head.Groups[2].Value.Trim());
            string? seller = null, asin = null;
            decimal? price = null;
            // A price at the end of the head line ("1 of: Title $8.97").
            if (Regex.Match(title.ToString(), $@"^(.*?)\s+({Money})$") is { Success: true } inline)
            {
                title.Clear().Append(inline.Groups[1].Value);
                price = ParseMoney(inline.Groups[2].Value);
            }
            var titleOpen = price is null;
            var j = i + 1;
            for (; j < lines.Count && price is null; j++)
            {
                var line = lines[j];
                if (Regex.IsMatch(line, @"^\d+\s+of\s*:", RegexOptions.IgnoreCase) || IsSectionEnd(line)) break;
                if (Regex.Match(line, @"^Sold by\s*:?\s*(.+?)(?:\s*\(seller profile\))?$", RegexOptions.IgnoreCase) is { Success: true } s) { seller = s.Groups[1].Value.Trim(); titleOpen = false; continue; }
                if (Regex.Match(line, @"\b(?:ASIN|Item model)\s*:?\s*([A-Z0-9]{10})\b") is { Success: true } a) { asin = a.Groups[1].Value; titleOpen = false; continue; }
                if (Regex.Match(line, $@"^({Money})$") is { Success: true } pr) { price = ParseMoney(pr.Groups[1].Value); break; }
                if (Regex.IsMatch(line, @"^(Condition|Supplied by|Business Price|Return eligible|Sold by)\b", RegexOptions.IgnoreCase)) { titleOpen = false; continue; }
                if (titleOpen && line.Length > 0) title.Append(' ').Append(line);
            }
            if (price is null) continue;
            items.Add(new FoundItem(Regex.Replace(title.ToString(), @"\s+", " ").Trim(), seller, Math.Max(1, qty), price.Value, asin));
            i = Math.Max(i, j - 1);
        }
        return items;
    }

    private static bool IsSectionEnd(string line) =>
        Regex.IsMatch(line, @"^(Shipping Address|Shipping Speed|Payment information|Item\(s\) Subtotal|Shipped on|Not Yet Shipped|Delivered|Billing address|Payment Method)\b", RegexOptions.IgnoreCase);

    /// <summary>
    /// Card transactions: "Visa ending in 1234: November 21, 2026: $105.39". A line in a refund
    /// section, or that says refund, is a refund.
    /// </summary>
    public static (IReadOnlyList<Charge> Charges, IReadOnlyList<Refund> Refunds) ParseTransactions(string text)
    {
        var charges = new List<Charge>();
        var refunds = new List<Refund>();
        var inRefunds = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (Regex.IsMatch(line, @"^(Refunds?|Refund Total|Refunded)\b", RegexOptions.IgnoreCase)) inRefunds = true;
            else if (Regex.IsMatch(line, @"^(Credit Card transactions|Transactions)\b", RegexOptions.IgnoreCase)) inRefunds = false;
            var m = Regex.Match(line, $@"^(?:(?<refund>Refund)\s*:?\s*(?:Completed\s*)?)?(?<card>.{{2,40}}?ending in \d{{4}})\s*:\s*(?<date>{DatePattern})\s*:\s*(?<amount>{Money})$", RegexOptions.IgnoreCase);
            if (!m.Success || ParseDate(m.Groups["date"].Value) is not { } d || ParseMoney(m.Groups["amount"].Value) is not { } amount) continue;
            var cardName = m.Groups["card"].Value.Trim();
            if (inRefunds || m.Groups["refund"].Success || amount < 0) refunds.Add(new Refund(d, Math.Abs(amount), cardName));
            else charges.Add(new Charge(d, amount, cardName));
        }
        return (charges, refunds);
    }

    public static DateOnly? ParseDate(string s) =>
        DateOnly.TryParseExact(s.Replace(".", "").Trim(), ["MMMM d, yyyy", "MMM d, yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    public static decimal? ParseMoney(string s)
    {
        var neg = s.Contains('-');
        var digits = Regex.Replace(s, @"[^\d.]", "");
        return decimal.TryParse(digits, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? (neg ? -v : v) : null;
    }

    private static decimal? Amount(string text, string label) =>
        Regex.Matches(text, $@"{label}\s*:?\s*({Money})", RegexOptions.IgnoreCase) is { Count: > 0 } ms ? ParseMoney(ms[^1].Groups[1].Value) : null;

    private static string? Match(string text, string pattern) =>
        Regex.Match(text, pattern, RegexOptions.IgnoreCase) is { Success: true } m ? m.Groups[1].Value : null;

    private static int LastIndex(string text, params string[] markers) =>
        markers.Select(m => text.LastIndexOf(m, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(-1).Min();
}
