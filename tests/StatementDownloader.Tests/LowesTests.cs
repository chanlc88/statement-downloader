using StatementDownloader.Core;
using StatementDownloader.Sites.Lowes;

namespace StatementDownloader.Tests;

/// <summary>Lowe's Purchase History and Order Details, as their text reads on the live pages. Made-up values.</summary>
public sealed class LowesTests
{
    private const string Href = "https://www.lowes.com/mylowes/orders/details?t=MTIz&s=abc&ih=Qg==";

    [Fact]
    public void Reads_a_purchase_history_entry()
    {
        var row = new LwRow(Href, "Order Date: Apr 15, 2026$126.73\n+179 Points\nTransaction #611111111\nView Details\nWrite a Review\n3/4-in x 10-ft Pine Moulding\nCompleted\n3\nBuy it Again");
        var l = LowesParsers.ParseRow(row)!;
        Assert.Equal(("611111111", new DateOnly(2026, 4, 15), 126.73m), (l.Number, l.Date, l.Total));
        var returned = LowesParsers.ParseRow(row with { Text = row.Text.Replace("Completed", "Returned") })!;
        Assert.NotEqual(l.Signature, returned.Signature);
        Assert.Null(LowesParsers.ParseRow(new LwRow(Href, "Buy it Again")));
    }

    private const string Details = """
        Orders & Purchases
        Order Details
        Transaction # 611111111
        Placed February 18, 2026$123.48
        Print Details
        Completed
        Completed Date: Wednesday, Feb 18, 2026
        Example Lowe's
        Example Toilet, 2-piece, 1.28 GPF
        Item #1000001 Model #EX-100
        $94.05 /ea.
        QTY 1
        Write a Review
        1 Star
        5 Stars
        $99.00
        $94.05
        Saved $4.95 with Lcc % Off Discount
        Silicone Caulk, White
        Item #1000002 Model #EX-200
        $7.12 /ea.
        QTY 3
        Write a Review
        $22.47
        $21.36
        Saved $1.11 with Lcc % Off Discount
        Buy it Again
        Payment Method
        My Lowe's Rewards Credit Card
        **** **** **** 1234
        Order Summary
        Subtotal
        $115.41
        Tax
        $8.07
        Total Billed
        $123.48
        Note:
        Item pricing may update in cart when reordering.
        """;

    private static readonly LwListed Listed = new("611111111", new DateOnly(2026, 2, 18), 123.48m, Href, "sig");

    [Fact]
    public void Reads_order_details()
    {
        var o = LowesParsers.ParseDetails(Details, Listed)!;
        Assert.Equal(2, o.Items.Count);
        Assert.Equal(("Example Toilet, 2-piece, 1.28 GPF", 1, 94.05m, "1000001"), (o.Items[0].Title, o.Items[0].Quantity, o.Items[0].UnitPrice, o.Items[0].ProductId));
        Assert.Equal((3, 7.12m), (o.Items[1].Quantity, o.Items[1].UnitPrice));
        // The subtotal is after the card discount: the item lines add up to it, and it plus tax is the total.
        Assert.Equal((115.41m, 0m, 8.07m, 123.48m), (o.Subtotal, o.Discount, o.Tax, o.Total));
        Assert.Equal(o.Subtotal, o.Items.Sum(i => i.UnitPrice * i.Quantity));
        Assert.Equal("My Lowe's Rewards Credit Card ending in 1234", o.Card);
        Assert.Equal(OrderStatus.Charged, Receipts.StatusOf(o));
    }

    [Fact]
    public void Reads_an_online_order_with_services_and_delivery()
    {
        // Online: items without an item number (a connector, an appliance pick-up), delivery under its
        // own heading, and the whole order shown a second time further down.
        const string online = """
            Order #300000000000000001
            Placed September 20, 2025
            $1,108.90
            Delivered
            Example Refrigerator, 26 cu ft
            Item #1000003 Model #EX-300
            $999.00 /ea.
            QTY 1
            $999.00
            $949.05
            Saved $49.95with  5% Lowe's Cardholder Discount
            10-ft Ice maker connector
            $18.97 /ea.
            QTY 1
            $18.97$18.02
            RECYCLED APPLIANCE PICK UP
            $50.00 /ea.
            QTY 1
            $50.00
            Payment Method
            My Lowe's Rewards Credit Card
            **** **** **** 1234
            Order Summary
            Subtotal
            $1,017.07
            Tax
            $52.83
            Delivery
            Appliance Delivery
            $39.00
            Total Billed
            $1,108.90
            Present or show this barcode for In-Store returns:
            Example Refrigerator, 26 cu ft
            Item #1000003 Model #EX-300
            $949.05 /ea.
            QTY 1
            Payment Method
            Order Summary
            Subtotal
            $1,017.07
            Tax
            $52.83
            Delivery
            $39.00
            Total Billed
            $1,108.90
            """;
        var o = LowesParsers.ParseDetails(online, Listed with { Number = "300000000000000001", Total = 1108.90m })!;
        Assert.Equal(["Example Refrigerator, 26 cu ft", "10-ft Ice maker connector", "RECYCLED APPLIANCE PICK UP"], o.Items.Select(i => i.Title));
        Assert.Equal([949.05m, 18.02m, 50.00m], o.Items.Select(i => i.UnitPrice));
        Assert.Equal((1017.07m, 39.00m, 52.83m, 1108.90m), (o.Subtotal, o.Shipping, o.Tax, o.Total));
        Assert.Equal(o.Subtotal, o.Items.Sum(i => i.UnitPrice * i.Quantity));
        Assert.Equal(o.Total, o.Subtotal + o.Shipping + o.Tax);
    }

    [Fact]
    public void A_protection_plan_covering_two_appliances_counts_once()
    {
        const string text = """
            Order Details 200000000000000001
            Placed December 26, 2024
            Example Washer
            Item #1000004 Model #EX-400
            $500.00 /ea.
            QTY 1
            $500.00
            $475.00
            Saved $25.00with  % Off Credit Promotion
            Home
            Item #1000009
            5-Year 2-Piece Protection Plan for Laundry
            Reference No: 0000000000000000000001
            $250.00
            Example Dryer
            Item #1000005 Model #EX-500
            $500.00 /ea.
            QTY 1
            $500.00
            $475.00
            Home
            Item #1000009
            5-Year 2-Piece Protection Plan for Laundry
            Reference No: 0000000000000000000001
            $250.00
            Payment Method
            My Lowe's Rewards Credit Card
            **** **** **** 1234
            Order Summary
            Subtotal
            $1,200.00
            Tax
            $84.00
            Total Billed
            $1,284.00
            """;
        var o = LowesParsers.ParseDetails(text, Listed with { Number = "200000000000000001", Total = 1284.00m })!;
        Assert.Equal(["Example Washer", "5-Year 2-Piece Protection Plan for Laundry", "Example Dryer"], o.Items.Select(i => i.Title));
        Assert.Equal("1000009", o.Items[1].ProductId);
        Assert.Equal(o.Subtotal, o.Items.Sum(i => i.UnitPrice * i.Quantity));
    }

    [Fact]
    public void Returned_items_count_with_a_refund_and_canceled_items_dont_count()
    {
        const string text = """
            Order #300000000000000002
            Placed August 3, 2025$212.00
            Pickup Complete
            Drywall panel, 1/2-in x 4-ft x 8-ft
            Item #1000006 Model #EX-600
            $15.00 /ea.
            QTY 10

            Original QTY 12
            $166.67
            $150.00
            Saved $16.67 with 10% Lowe's Cardholder Discount
            Drywall screws, 5-lb
            Item #1000007 Model #EX-700
            $20.00 /ea.
            QTY 1
            5% off with Shop, Subscribe & Save
            $22.22
            $20.00
            Subscribe & Save
            Return Completed
            You're all set! Expect to see your refund soon.
            Return Initiated
            Return Completed
            Drywall panel, 1/2-in x 4-ft x 8-ft
            Item #1000006 Model #EX-600
            $15.00 /ea.
            QTY 2
            $33.33
            $30.00
            Canceled
            Corner bead, 8-ft
            Item #1000008 Model #EX-800
            $3.00 /ea.
            QTY 5
            $15.00
            Payment Method
            My Lowe's Rewards Credit Card
            **** **** **** 1234
            Order Summary
            Subtotal
            $200.00
            Tax
            $12.00
            Total Billed
            $212.00
            """;
        var o = LowesParsers.ParseDetails(text, Listed with { Number = "300000000000000002", Total = 212.00m })!;
        Assert.Equal([(10, 15.00m), (1, 20.00m), (2, 15.00m)], o.Items.Select(i => (i.Quantity, i.UnitPrice)));
        Assert.Equal(o.Subtotal, o.Items.Sum(i => i.UnitPrice * i.Quantity));
        // The returned panels' $30.00 and their share of the tax (6%) come back.
        Assert.Equal(31.80m, Assert.Single(o.Refunds).Amount);
    }

    [Fact]
    public void The_card_is_the_one_that_isnt_rewards_money_or_a_gift_card()
    {
        static string? Card(string payment) => LowesParsers.ParseDetails(Details.Replace("""
            My Lowe's Rewards Credit Card
            **** **** **** 1234
            """, payment), Listed)!.Card;
        Assert.Equal("Visa ending in 0158", Card("$10.00 MyLowe's Money Applied\n**** **** **** 7649\nVISA\n**** **** **** 0158"));
        Assert.Equal("My Lowe's Rewards Credit Card ending in 7649", Card("GC\n**** **** **** 3848\nMy Lowe's Rewards Credit Card\n**** **** **** 7649"));
    }

    [Fact]
    public void Details_for_another_purchase_are_not_read() =>
        Assert.Null(LowesParsers.ParseDetails(Details, Listed with { Number = "699999999" }));
}
