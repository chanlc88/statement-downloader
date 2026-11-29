using StatementDownloader.Core;
using StatementDownloader.Sites.HomeDepot;

namespace StatementDownloader.Tests;

/// <summary>Home Depot's Purchase History and Order Details, in the shapes the live pages use. Made-up values.</summary>
public sealed class HomeDepotTests
{
    private const string Link = "https://www.homedepot.com/myaccount/order-details?orderNumber={0}&salesDate={1}&storeNumber=101&transactionId=1234&registerNumber=9&transactionType={2}&POJobName={3}&orderOrigin=%23101%2C%20Example&index=0&encryptedOrderNumbers=abc%3D";

    private static HdRow Row(string number, string date, string type, string job, string total) =>
        new(string.Format(Link, number, date, type, Uri.EscapeDataString(job)), $"# {number}\t\n{date[5..7]}/{date[8..]}/{date[2..4]}\n{job}\n - 1234\nPat Example\n{total}");

    [Fact]
    public void Reads_store_and_online_rows()
    {
        var store = HomeDepotParsers.ParseRow(Row("00009-11111", "2026-11-27", "S", "0", "$16.03"))!;
        Assert.Equal(("00009-11111", "00009-11111", new DateOnly(2026, 11, 27), 16.03m, (string?)null), (store.Key, store.Number, store.Date, store.Total, store.Job));

        var online = HomeDepotParsers.ParseRow(Row("WH10000001", "2026-02-11", "S", "12 Example St", "$1,083.55"))!;
        Assert.Equal(("WH10000001", 1083.55m, "12 Example St", true), (online.Key, online.Total, online.Job, online.Online));
        // A return row: same number, negative total ("$-739.43").
        Assert.Equal(-739.43m, HomeDepotParsers.ParseRow(Row("WH10000001", "2026-02-13", "S", "Add PO/Job Name", "$-739.43"))!.Total);
    }

    [Fact]
    public void An_online_orders_rows_are_one_purchase_with_its_charges_and_refunds()
    {
        var rows = new[]
        {
            Row("WH10000001", "2025-11-28", "S", "Add PO/Job Name", "$1,927.17"),
            Row("WH10000001", "2025-11-28", "S", "Add PO/Job Name", "$-1,927.17"),
            Row("WH10000001", "2026-01-20", "S", "12 Example St", "$925.50"),
            Row("00009-11111", "2026-11-27", "S", "0", "$16.03"),
            Row("00009-22222", "2026-11-28", "S", "0", "$-4.00"),   // a return at the till: its own receipt
        }.Select(HomeDepotParsers.ParseRow).OfType<HdListed>().ToList();

        var grouped = HomeDepotParsers.Group(rows);
        Assert.Equal(3, grouped.Count);
        var order = grouped.Single(g => g.Number == "WH10000001");
        Assert.Equal((new DateOnly(2025, 11, 28), "12 Example St"), (order.Date, order.Job));
        Assert.Equal([1927.17m, 925.50m], order.Charges.Select(c => c.Amount));
        Assert.Equal(new Refund(new DateOnly(2025, 11, 28), 1927.17m), Assert.Single(order.Refunds));
        // A new row on the order changes what SD knows of it, so it's read again.
        var more = HomeDepotParsers.Group(rows.Append(HomeDepotParsers.ParseRow(Row("WH10000001", "2026-02-01", "S", "0", "$-25.00"))!));
        Assert.NotEqual(order.Signature, more.Single(g => g.Number == "WH10000001").Signature);
    }

    private static HdListed Listed(string key = "00009-11111") => new(key, key, new DateOnly(2026, 11, 27), 16.03m, null, "https://example/", "sig");

    [Fact]
    public void Reads_the_number_printed_on_a_store_receipt()
    {
        const string text = "100 EXAMPLE RD NE 0101 00009 01234 11/27/26 02:41 PM SALE SELF CHECKOUT ... TOTAL $16.03 ... 0101 11/27/26 02:41 PM 0101 9 01234 11/27/2026 0744";
        Assert.Equal("00009-01234", HomeDepotParsers.PrintedReceiptNumber(text, new DateOnly(2026, 11, 27)));
        Assert.Null(HomeDepotParsers.PrintedReceiptNumber(text, new DateOnly(2026, 11, 28)));   // another day's receipt
        Assert.Null(HomeDepotParsers.PrintedReceiptNumber("Order Summary $16.03", new DateOnly(2026, 11, 27)));
    }

    [Fact]
    public void A_receipt_whose_number_Home_Depot_rewrote_keeps_its_record()
    {
        var day = new DateOnly(2026, 11, 27);
        var known = new[] { new KnownOrder("00009-01234", day, OrderStatus.Charged, DateTimeOffset.UtcNow, "sig") };
        // Home Depot's link now shows the transaction 01234 as 12340.
        Assert.Equal("00009-01234", HomeDepotParsers.RecordKey(Listed("00009-12340") with { Date = day }, known));
        Assert.True(HomeDepotParsers.SameStoreReceipt("00009-01234", "00009-12340"));
        // Not the same: another register, other digits, another day, or an exact record of its own.
        Assert.False(HomeDepotParsers.SameStoreReceipt("00008-01234", "00009-12340"));
        Assert.False(HomeDepotParsers.SameStoreReceipt("00009-01234", "00009-12345"));
        Assert.Equal("00009-12340", HomeDepotParsers.RecordKey(Listed("00009-12340") with { Date = day.AddDays(1) }, known));
        var both = known.Append(known[0] with { OrderNumber = "00009-12340" });
        Assert.Equal("00009-12340", HomeDepotParsers.RecordKey(Listed("00009-12340") with { Date = day }, both));
        Assert.Equal("WH10000001", HomeDepotParsers.RecordKey(Listed("WH10000001") with { Date = day }, known));
    }

    [Theory]
    [InlineData("Oops!! Something went wrong. Please refresh page", true)]
    [InlineData("Something went wrong", true)]
    [InlineData("View Receipt", false)]
    public void Recognizes_the_Order_Details_error(string text, bool expected) =>
        Assert.Equal(expected, HomeDepotParsers.DetailsError.IsMatch(text));

    [Fact]
    public void History_only_orders_hold_money_and_jobs_without_claiming_details()
    {
        var rows = new[]
        {
            Row("WX55555555", "2026-10-20", "S", "Example job", "$50.00"),
            Row("WX55555555", "2026-10-20", "S", "0", "$-7.00"),
            Row("WX55555555", "2026-10-20", "S", "0", "$12.00"),
        }.Select(r => HomeDepotParsers.ParseRow(r)!).ToList();
        var listed = Assert.Single(HomeDepotParsers.Group(rows));
        var summary = HomeDepotParsers.FromHistory(listed)!;
        Assert.Equal(62m, summary.Total);
        Assert.Equal(7m, Assert.Single(summary.Refunds).Amount);
        Assert.Equal("Example job", summary.Job);
        Assert.Equal(listed.Signature, summary.ListSignature);
        Assert.True(summary.DetailsPending);
        Assert.Empty(summary.Items);
        Assert.Null(summary.InvoiceTempPath);
        Assert.Equal(listed.Signature, Assert.Single(HomeDepotParsers.Group(rows.AsEnumerable().Reverse())).Signature);
        Assert.Null(HomeDepotParsers.FromHistory(Assert.Single(HomeDepotParsers.Group(rows.Append(rows[0] with { Total = null })))));
    }

    [Fact]
    public void The_same_purchase_link_ignores_changes_to_order_row_index()
    {
        var href = Row("11111-22222", "2026-10-03", "S", "Example job", "$15.00").Href;
        Assert.True(HomeDepotParsers.SameHistoryPurchase(href, href.Replace("index=0", "index=12")));
        Assert.False(HomeDepotParsers.SameHistoryPurchase(href, href.Replace("2026-10-03", "2026-10-04")));
    }

    [Fact]
    public void A_loading_receipt_is_not_saved_even_if_a_placeholder_amount_is_visible()
    {
        var row = Row("33333-44444", "2026-10-03", "S", "Example job", "$0.00");
        var loading = HomeDepotParsers.ParseRow(row with { Loading = true })!;
        Assert.Null(HomeDepotParsers.FromHistory(loading));
        var settled = HomeDepotParsers.ParseRow(row)!;
        Assert.Equal(0m, HomeDepotParsers.FromHistory(settled)!.Total);
    }

    [Fact]
    public void Finds_a_compact_card_by_its_displayed_number_if_its_link_has_no_number()
    {
        var row = Row("55555-66666", "2026-10-03", "S", "Example job", "$11.00");
        row = row with { Href = row.Href.Replace("orderNumber=55555-66666", "orderNumber=undefined") };
        var listed = HomeDepotParsers.ParseRow(row)!;
        var refreshed = row with { Href = row.Href.Replace("index=0", "index=4") };
        Assert.True(HomeDepotParsers.MatchesHistoryCard(listed, refreshed));
        Assert.False(HomeDepotParsers.MatchesHistoryCard(listed, refreshed with { Href = refreshed.Href.Replace("2026-10-03", "2026-10-04") }));
    }

    [Fact]
    public void Reads_an_in_store_receipt()
    {
        var d = new HdDetails
        {
            Heading = "RECEIPT # 00009-11111",
            Date = "November 27, 2026",
            Total = "$16.03",
            Payment = "visa-card - 1234",
            Job = "0",
            Items = [new("HUSKY 10 in. Metal Tool Box", "https://www.homedepot.com/p/Husky-Tool-Box/312345678", "Qty: 1", ["$14.88", "$19.98"])],
            Summary = ["Subtotal:", "$14.88", "ProXtra Savings:", "-$5.10", "Sales Tax:", "$1.15", "Total:", "$16.03"],
        };
        var o = HomeDepotParsers.ParseDetails(d, Listed())!;
        // The price paid ($14.88, regular $19.98) and the subtotal are already after the ProXtra
        // savings, which the page shows for information: they aren't taken off again.
        Assert.Equal(("HUSKY 10 in. Metal Tool Box", 1, 14.88m, "312345678"), (o.Items[0].Title, o.Items[0].Quantity, o.Items[0].UnitPrice, o.Items[0].ProductId));
        Assert.Equal((14.88m, 0m, 0m, 1.15m, 16.03m), (o.Subtotal, o.Shipping, o.Discount, o.Tax, o.Total));
        Assert.Equal("Visa ending in 1234", o.Card);
        Assert.Null(o.Job);
        Assert.Equal(OrderStatus.Charged, Receipts.StatusOf(o));
    }

    [Fact]
    public void An_online_orders_subtotal_at_regular_prices_becomes_the_prices_paid()
    {
        // Online, the subtotal is at regular prices (10 × $80.00) and ProXtra Savings come off after it;
        // the item shows the price paid ($50.00 a case).
        var d = new HdDetails
        {
            Items = [new("Vinyl plank flooring, 24 sq. ft./case", "/p/flooring/300000001", "Qty: 10", ["$50.00", "$80.00", "Save 37%"])],
            Summary = ["Subtotal:", "$800.00", "ProXtra Savings:", "-$300.00", "Pickup:", "FREE", "Sales Tax:", "$40.00", "Total:", "$540.00"],
        };
        var o = HomeDepotParsers.ParseDetails(d, Listed("WH10000001"))!;
        Assert.Equal((500.00m, 0m, 40.00m, 540.00m), (o.Subtotal, o.Discount, o.Tax, o.Total));
        Assert.Equal(o.Subtotal, o.Items.Sum(i => i.UnitPrice * i.Quantity));
    }

    [Fact]
    public void Works_out_whether_a_price_is_for_one_or_for_all()
    {
        Summary(["$5.00"], "$15.00");   // per unit: 3 × $5.00
        Summary(["$15.00"], "$15.00");  // for all three
        static void Summary(List<string> prices, string subtotal)
        {
            var d = new HdDetails { Items = [new("Wood screws, 100 pack", null, "Qty: 3", prices)], Summary = ["Subtotal:", subtotal, "Sales Tax:", "$1.05", "Total:", "$16.05"] };
            var item = HomeDepotParsers.ParseDetails(d, Listed())!.Items.Single();
            Assert.Equal((3, 5.00m), (item.Quantity, item.UnitPrice));
        }
    }

    [Fact]
    public void A_return_is_negative_throughout_and_adds_up()
    {
        var d = new HdDetails
        {
            Items = [new("Shop vac", null, "Qty: -1", ["-$99.00"])],
            Summary = ["Subtotal:", "-$99.00", "ProXtra Savings:", "$10.00", "Sales Tax:", "-$6.93", "Total:", "-$95.93"],
            Job = "12 Example St",
        };
        var o = HomeDepotParsers.ParseDetails(d, Listed("WH10000001-20260213-R"))!;
        Assert.Equal(o.Total, o.Subtotal + o.Shipping - o.Discount + o.Tax);
        Assert.Equal(("WH10000001-20260213-R", "12 Example St"), (o.OrderNumber, o.Job));

        var record = new OrderRecord { Total = o.Total, Tax = o.Tax, Discount = o.Discount, Items = [new OrderItem { LineTotal = -99.00m, Quantity = 1 }] };
        Allocation.Apply(record);
        Assert.Equal(-95.93m, record.Items.Single().Amount);
    }

    [Fact]
    public void Summary_lines_pair_labels_with_amounts()
    {
        var pairs = HomeDepotParsers.Pairs(["Subtotal:", "$1.00", "Note", "Delivery:", "$2.00", "Total:", "$3.00"]);
        Assert.Equal([("Subtotal", 1.00m), ("Delivery", 2.00m), ("Total", 3.00m)], pairs);
        Assert.Null(HomeDepotParsers.CleanJob("Add PO/Job Name"));
        Assert.Equal("Rumson", HomeDepotParsers.CleanJob(" Rumson "));
    }
}
