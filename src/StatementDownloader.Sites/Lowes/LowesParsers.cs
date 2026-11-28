using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using StatementDownloader.Core;
using StatementDownloader.Sites.Amazon;

namespace StatementDownloader.Sites.Lowes;

/// <summary>A purchase in Lowe's Purchase History: its View Details link and the text around it.</summary>
public sealed record LwRow(string Href, string Text);

/// <summary>A purchase as Purchase History lists it.</summary>
public sealed record LwListed(string Number, DateOnly Date, decimal? Total, string Href, string Signature);

/// <summary>Reads Lowe's Purchase History and Order Details from their text. Pure functions, tested with made-up samples.</summary>
public static class LowesParsers
{
    private const string Money = @"-?\$\s?-?[\d,]+\.\d{2}";

    /// <summary>"Order Date: Apr 15, 2026$126.73 · +179 Points · Transaction #611882334 · View Details · … items … Completed".</summary>
    public static LwListed? ParseRow(LwRow row)
    {
        var t = row.Text.Replace(' ', ' ');
        var number = Regex.Match(t, @"(?:Transaction|Order|Invoice)\s*#\s*(\d{5,})", RegexOptions.IgnoreCase) is { Success: true } n ? n.Groups[1].Value : null;
        var dm = Regex.Match(t, @"Order Date:\s*([A-Z][a-z]{2,8}\.? \d{1,2}, \d{4})\s*(" + Money + ")?");
        if (number is null || !dm.Success || AmazonParsers.ParseDate(dm.Groups[1].Value) is not { } date) return null;
        decimal? total = dm.Groups[2].Success ? AmazonParsers.ParseMoney(dm.Groups[2].Value) : null;
        var words = Regex.Matches(t, @"\b(Completed|Delivered|Returned|Canceled|Cancelled|In Progress|Ready for Pickup|Shipped|Refunded)\b", RegexOptions.IgnoreCase)
            .Select(m => m.Value.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal);
        var signature = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{total}|{string.Join(",", words)}")))[..16];
        return new(number, date, total, row.Href, signature);
    }

    /// <summary>
    /// The Order Details page's text. Each item: its name, "Item #… Model #…", "$94.05 /ea.", "QTY 2",
    /// then the regular and paid line totals ("$198.00", "$188.10", "Saved $9.90 with …"). The
    /// summary: Subtotal (already after the item savings), Tax, Total Billed.
    /// </summary>
    public static FoundOrder? ParseDetails(string text, LwListed listed)
    {
        var lines = text.Replace(' ', ' ').Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (!lines.Any(l => l.Contains(listed.Number, StringComparison.Ordinal))) return null;
        int Index(Func<string, bool> f, int from = 0) { for (var i = from; i < lines.Count; i++) if (f(lines[i])) return i; return -1; }
        static bool IsMoney(string s) => Regex.IsMatch(s, "^" + Money + "$");

        var payAt = Index(l => Regex.IsMatch(l, @"^Payment Method", RegexOptions.IgnoreCase));
        var summaryAt = Index(l => Regex.IsMatch(l, @"^Order Summary$", RegexOptions.IgnoreCase));
        var itemsEnd = new[] { payAt, summaryAt }.Where(i => i >= 0).DefaultIfEmpty(lines.Count).Min();

        // Each item has a "$94.05 /ea." line; its name is just above it (above "Item #… Model #…" when
        // there is one: services such as an appliance pick-up have none). After the price come the
        // quantity, then the line total at regular price and the line total paid ("Saved …" between).
        static bool IsEach(string s) => Regex.IsMatch(s, "^" + Money + @"\s*/\s*ea\.?$", RegexOptions.IgnoreCase);
        static bool Junk(string s) => Regex.IsMatch(s, @"^(\d Stars?|Write a Review|Buy it Again|Buy all Again|View Return Policy|Track Package|Subscribe & Save)$", RegexOptions.IgnoreCase)
                                      || s.StartsWith("Saved ", StringComparison.OrdinalIgnoreCase)
                                      || Regex.IsMatch(s, @"^Original QTY\b|\boff with\b", RegexOptions.IgnoreCase);
        // An online order is shown in sections by status. Items under "Canceled" weren't bought (the
        // subtotal leaves them out); items under "Return Completed" were, and their refund is recorded.
        var items = new List<FoundItem>();
        var plans = new HashSet<string>(StringComparer.Ordinal);
        var section = "";
        decimal returned = 0;
        for (var i = 1; i < itemsEnd; i++)
        {
            if (Regex.IsMatch(lines[i], @"^(Canceled|Cancelled)$", RegexOptions.IgnoreCase)) { section = "canceled"; continue; }
            if (Regex.IsMatch(lines[i], @"^(Return Completed|Returned|Refunded)$", RegexOptions.IgnoreCase)) { section = "returned"; continue; }
            if (Regex.IsMatch(lines[i], @"^(Delivered|Pickup Complete|Picked Up|Shipped|Ready for Pickup|In Progress|Completed)$", RegexOptions.IgnoreCase)) { section = ""; continue; }
            // A protection plan: "Item #… · its name · Reference No: … · $249.94", with no price each.
            // A plan covering two appliances is shown under each of them: it's counted once.
            if (Regex.Match(lines[i], @"^Reference No:?\s*(\S+)", RegexOptions.IgnoreCase) is { Success: true } refNo)
            {
                if (i + 1 < itemsEnd && IsMoney(lines[i + 1]) && plans.Add(refNo.Groups[1].Value))
                {
                    var planId = i >= 2 ? Regex.Match(lines[i - 2], @"^Item #\s*(\d+)") : Match.Empty;
                    items.Add(new FoundItem(lines[i - 1], "Lowe's", 1, AmazonParsers.ParseMoney(lines[i + 1])!.Value, planId.Success ? planId.Groups[1].Value : null));
                }
                continue;
            }
            if (!IsEach(lines[i])) continue;
            var k = i - 1;
            var id = Regex.Match(lines[k], @"^Item #\s*(\d+)");
            if (id.Success) k--;
            while (k >= 0 && Junk(lines[k])) k--;
            if (k < 0) continue;
            var title = lines[k];
            var each = AmazonParsers.ParseMoney(Regex.Match(lines[i], Money).Value);
            decimal? paid = null;
            var qty = 1;
            for (var j = i + 1; j < itemsEnd; j++)
            {
                var l = lines[j];
                if (Regex.Match(l, @"^QTY\s*:?\s*(-?\d+)$", RegexOptions.IgnoreCase) is { Success: true } q) qty = Math.Max(1, Math.Abs(int.Parse(q.Groups[1].Value, CultureInfo.InvariantCulture)));
                // The last amount is the line total paid. The regular and paid totals can share a line ("$18.97$18.02").
                else if (Regex.IsMatch(l, "^(" + Money + @"\s*)+$")) paid = AmazonParsers.ParseMoney(Regex.Matches(l, Money)[^1].Value);
                else if (Junk(l)) continue;
                else break;                                                  // the next item's name
            }
            // The price each when shown; otherwise the line total over the quantity.
            var unit = paid is { } p && each is { } ea && Math.Abs(ea * qty - p) > 0.05m ? Math.Round(p / qty, 2) : each ?? (paid is { } p2 ? Math.Round(p2 / qty, 2) : null);
            if (unit is null || section == "canceled") continue;
            if (section == "returned") returned += paid ?? unit.Value * qty;
            items.Add(new FoundItem(title, "Lowe's", qty, unit.Value, id.Success ? id.Groups[1].Value : null));
        }

        decimal? subtotal = null, total = null;
        decimal tax = 0, shipping = 0, discount = 0;
        if (summaryAt >= 0)
            for (var i = summaryAt + 1; i < lines.Count - 1; i++)
            {
                if (Regex.IsMatch(lines[i], @"^(Note:|Back to Top)", RegexOptions.IgnoreCase)) break;
                if (!IsMoney(lines[i + 1]) || IsMoney(lines[i])) continue;
                var label = lines[i].TrimEnd(':');
                var amount = AmazonParsers.ParseMoney(lines[i + 1])!.Value;
                if (Regex.IsMatch(label, @"^Sub ?total", RegexOptions.IgnoreCase)) subtotal = amount;
                // The summary ends at its total (online orders show the whole order again below it).
                else if (Regex.IsMatch(label, @"Total", RegexOptions.IgnoreCase)) { total = amount; break; }
                else if (Regex.IsMatch(label, @"\bTax\b", RegexOptions.IgnoreCase)) tax += amount;
                else if (Regex.IsMatch(label, @"Gift Card|Lowe's Money|MyLowe's Money|Store Credit", RegexOptions.IgnoreCase)) { }
                else if (amount < 0 || Regex.IsMatch(label, @"Discount|Saving|Coupon|Promo", RegexOptions.IgnoreCase)) discount += Math.Abs(amount);
                else shipping += amount;
                i++;
            }
        total ??= listed.Total;
        if (items.Count == 0 && total is null) return null;

        // Payment Method lists each way of paying as a name and a masked number ("**** 7649"). The
        // card is the one that isn't MyLowe's Money or a gift card ("GC"), which can come first.
        string? card = null;
        if (payAt >= 0)
        {
            var payments = new List<(string Name, string Last4)>();
            for (var i = payAt + 1; i + 1 < lines.Count && i < payAt + 12; i++)
                if (!lines[i].Contains('*') && Regex.Match(lines[i + 1], @"^\*[*\s]+(\d{4})$") is { Success: true } m)
                    payments.Add((lines[i], m.Groups[1].Value));
            var pick = payments.LastOrDefault(p => !Regex.IsMatch(p.Name, @"Money|^GC$|Gift", RegexOptions.IgnoreCase));
            if (pick.Name is null && payments.Count > 0) pick = payments[^1];
            if (pick.Name is not null)
                card = $"{(Regex.IsMatch(pick.Name, @"^[A-Z]{2,}$") ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(pick.Name.ToLowerInvariant()) : pick.Name)} ending in {pick.Last4}";
        }
        var date = lines.Select(l => Regex.Match(l, @"Placed\s+([A-Z][a-z]+ \d{1,2}, \d{4})")).FirstOrDefault(m => m.Success) is { } pm && AmazonParsers.ParseDate(pm.Groups[1].Value) is { } pd ? pd : listed.Date;
        var status = string.Join(" ", lines.Take(Math.Min(lines.Count, 30)));
        // The refund for returned items: what was paid for them, and their share of the tax.
        var refund = returned > 0 && subtotal is > 0 ? Math.Round(returned * (1 + tax / subtotal.Value), 2) : returned;
        return new FoundOrder
        {
            OrderNumber = listed.Number,
            OrderDate = date,
            Items = items,
            Subtotal = subtotal ?? items.Sum(i => i.UnitPrice * i.Quantity),
            Shipping = shipping,
            Discount = discount,
            Tax = tax,
            Total = total ?? 0,
            Card = card,
            Charged = !Regex.IsMatch(status, @"\b(In Progress|Processing)\b", RegexOptions.IgnoreCase),
            // The page doesn't say when the refund was made: the date it was first seen is used.
            Refunds = refund > 0 ? [new Refund(default, refund, card)] : [],
            Cancelled = Regex.IsMatch(status, @"\bCancell?ed\b", RegexOptions.IgnoreCase) && items.Count == 0,
            ListSignature = listed.Signature,
        };
    }
}
