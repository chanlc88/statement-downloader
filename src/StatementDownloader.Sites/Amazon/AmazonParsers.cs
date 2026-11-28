using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using StatementDownloader.Core;

namespace StatementDownloader.Sites.Amazon;

/// <summary>An order as the Your Orders list shows it.</summary>
public sealed record ListedOrder(string OrderNumber, DateOnly OrderDate, decimal? Total, bool Cancelled, string Signature);

/// <summary>
/// Reads Amazon's pages from their text (as the browser renders it), not their markup, so small
/// layout changes don't break it. Pure functions, tested with made-up samples.
/// </summary>
public static partial class AmazonParsers
{
    private const string DatePattern = @"[A-Z][a-z]+\.? \d{1,2}, \d{4}";
    private const string Money = @"-?\$\s?[\d,]+\.\d{2}";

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
