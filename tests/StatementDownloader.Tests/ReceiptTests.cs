using Microsoft.Extensions.Logging.Abstractions;
using StatementDownloader.App;
using StatementDownloader.Core;
using StatementDownloader.Sites.Amazon;

namespace StatementDownloader.Tests;

/// <summary>Allocation, re-read rules, CSV and the Amazon parsers. Made-up orders only.</summary>
public sealed class ReceiptLogicTests
{
    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    [Fact]
    public void Split_adds_up_exactly_and_gives_the_odd_cent_to_the_largest()
    {
        var shares = Allocation.Split(1.00m, [1m, 1m, 1m]);
        Assert.Equal(1.00m, shares.Sum());
        Assert.All(shares, s => Assert.InRange(s, 0.33m, 0.34m));

        var weighted = Allocation.Split(7.42m, [89.00m, 8.97m]);
        Assert.Equal(7.42m, weighted.Sum());
        Assert.True(weighted[0] > weighted[1] * 9);
        Assert.Equal([0.50m, 0.50m], Allocation.Split(1.00m, [0m, 0m]));
        Assert.Empty(Allocation.Split(5m, []));
    }

    [Fact]
    public void Items_add_up_to_the_total_after_refunds()
    {
        var order = new OrderRecord
        {
            OrderNumber = "111-0000000-0000001", Subtotal = 97.97m, Shipping = 5.99m, Discount = 3.00m, Tax = 7.42m, Total = 108.38m,
            Refunds = [new Refund(D(2026, 11, 30), 9.65m)],
            Items = [new OrderItem { LineTotal = 89.00m, Quantity = 1 }, new OrderItem { LineTotal = 8.97m, Quantity = 1 }],
        };
        Allocation.Apply(order);
        Assert.Equal(order.Total - order.RefundTotal, order.Items.Sum(i => i.Amount));
        Assert.Equal(order.Tax, order.Items.Sum(i => i.Tax));
        Assert.Equal(order.Shipping, order.Items.Sum(i => i.Shipping));
    }

    [Fact]
    public void Rereads_open_changed_and_recent_orders_only()
    {
        var today = D(2026, 11, 28);
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        KnownOrder K(DateOnly placed, OrderStatus status, int daysSinceRead, string sig = "a") => new("1", placed, status, now.AddDays(-daysSinceRead), sig);

        Assert.True(Receipts.NeedsReread(K(D(2026, 11, 27), OrderStatus.Open, 0), "a", today, now));             // not charged yet
        Assert.False(Receipts.NeedsReread(K(D(2026, 1, 2), OrderStatus.Open, 0), "a", today, now));              // never charged; given up
        Assert.True(Receipts.NeedsReread(K(D(2026, 8, 1), OrderStatus.Charged, 1), "b", today, now));            // the list shows something new
        Assert.False(Receipts.NeedsReread(K(D(2026, 11, 20), OrderStatus.Charged, 1), "a", today, now));         // recent, read yesterday
        Assert.True(Receipts.NeedsReread(K(D(2026, 11, 1), OrderStatus.Charged, 8), "a", today, now));           // recent, a week since
        Assert.False(Receipts.NeedsReread(K(D(2026, 6, 1), OrderStatus.Charged, 90), "a", today, now));          // old and unchanged
        Assert.False(Receipts.NeedsReread(K(D(2026, 11, 27), OrderStatus.Cancelled, 9), "b", today, now));
    }

    [Fact]
    public void Status_follows_charges_refunds_and_cancellation()
    {
        FoundOrder O(bool cancelled = false, decimal charged = 0, decimal refunded = 0) => new()
        {
            OrderNumber = "1", OrderDate = D(2026, 11, 1), Total = 10m, Cancelled = cancelled,
            Charges = charged > 0 ? [new Charge(D(2026, 11, 2), charged)] : [],
            Refunds = refunded > 0 ? [new Refund(D(2026, 11, 3), refunded)] : [],
        };
        Assert.Equal(OrderStatus.Open, Receipts.StatusOf(O()));
        Assert.Equal(OrderStatus.Charged, Receipts.StatusOf(O(charged: 10)));
        Assert.Equal(OrderStatus.Charged, Receipts.StatusOf(O(charged: 10, refunded: 4)));
        Assert.Equal(OrderStatus.Refunded, Receipts.StatusOf(O(charged: 10, refunded: 10)));
        Assert.Equal(OrderStatus.Cancelled, Receipts.StatusOf(O(cancelled: true)));
    }

    [Fact]
    public void Csv_quotes_cells_and_defuses_formulas()
    {
        Assert.Equal("\"a, b\"", ReceiptCsv.Escape("a, b"));
        Assert.Equal("\"say \"\"hi\"\"\"", ReceiptCsv.Escape("say \"hi\""));
        Assert.Equal("'=HYPERLINK(1)", ReceiptCsv.Escape("=HYPERLINK(1)"));
        Assert.Equal("-3.00", ReceiptCsv.Escape("-3.00"));

        var order = new OrderRecord
        {
            AccountId = "amazon", OrderNumber = "111-0000000-0000001", OrderDate = D(2026, 11, 20), Total = 10.70m, Tax = 0.70m, Status = OrderStatus.Charged,
            Items = [new OrderItem { Title = "Widget, large", Quantity = 2, UnitPrice = 5m, LineTotal = 10m, Tax = 0.70m }],
        };
        var lines = ReceiptCsv.Write([order], _ => "Amazon").Trim().Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("Amazon,111-0000000-0000001,2026-11-20,charged,,,\"Widget, large\",,2,5.00,10.00,0.70", lines[1]);
        Assert.EndsWith(",10.70,new,,,,", lines[1].TrimEnd('\r'));
    }

    // ---- Amazon pages, as their text reads. Made up; the layout follows the real pages.

    private const string Card = """
        ORDER PLACED
        November 20, 2026
        TOTAL
        $105.39
        SHIP TO
        Pat Example
        ORDER # 111-0000000-0000001
        View order details
        View invoice
        Delivered November 22
        Your package was left near the front door.
        Cordless drill, 20V
        Buy it again
        """;

    private const string Invoice = """
        Final Details for Order #111-0000000-0000001
        Print this page for your records.
        Order Placed: November 20, 2026
        Amazon.com order number: 111-0000000-0000001
        Order Total: $102.39
        Shipped on November 21, 2026
        Items Ordered	Price
        1 of: Cordless drill, 20V, with two batteries and
        a charger
        Sold by: Amazon.com Services, Inc
        Condition: New
        $89.00
        2 of: Toilet flapper, universal
        Sold by: Example Plumbing Co (seller profile)
        Condition: New
        $4.49
        Shipping Address:
        Pat Example
        1 Example St
        Payment information
        Payment Method:
        Visa | Last digits: 1234
        Item(s) Subtotal: $97.98
        Shipping & Handling: $0.00
        Your Coupon Savings: -$3.00
        -----
        Total before tax: $94.98
        Estimated tax to be collected: $7.41
        -----
        Grand Total: $102.39
        Credit Card transactions
        Visa ending in 1234: November 21, 2026: $102.39
        Refunds
        Visa ending in 1234: December 1, 2026: $4.85
        """;

    [Fact]
    public void Reads_an_order_card()
    {
        var o = Assert.IsType<ListedOrder>(AmazonParsers.ParseCard(Card));
        Assert.Equal("111-0000000-0000001", o.OrderNumber);
        Assert.Equal(D(2026, 11, 20), o.OrderDate);
        Assert.Equal(105.39m, o.Total);
        Assert.False(o.Cancelled);
        Assert.Null(AmazonParsers.ParseCard("Buy it again\nRecommended for you"));
    }

    [Fact]
    public void Card_signature_ignores_delivery_dates_but_not_returns()
    {
        var arriving = AmazonParsers.Signature("Arriving tomorrow", 10m);
        Assert.Equal(arriving, AmazonParsers.Signature("Arriving today by 10pm", 10m));
        Assert.NotEqual(arriving, AmazonParsers.Signature("Delivered November 22", 10m));
        Assert.NotEqual(AmazonParsers.Signature("Delivered November 22", 10m), AmazonParsers.Signature("Delivered November 22\nReturn started", 10m));
    }

    [Fact]
    public void Reads_an_invoice()
    {
        var o = AmazonParsers.ParseInvoice(Invoice, "111-0000000-0000001")!;
        Assert.Equal(D(2026, 11, 20), o.OrderDate);
        Assert.Equal(2, o.Items.Count);
        Assert.Equal("Cordless drill, 20V, with two batteries and a charger", o.Items[0].Title);
        Assert.Equal("Amazon.com Services, Inc", o.Items[0].Seller);
        Assert.Equal((1, 89.00m), (o.Items[0].Quantity, o.Items[0].UnitPrice));
        Assert.Equal(("Example Plumbing Co", 2, 4.49m), (o.Items[1].Seller, o.Items[1].Quantity, o.Items[1].UnitPrice));
        Assert.Equal((97.98m, 0m, 3.00m, 7.41m, 102.39m), (o.Subtotal, o.Shipping, o.Discount, o.Tax, o.Total));
        Assert.Equal("Visa ending in 1234", o.Card);
        Assert.Equal(new Charge(D(2026, 11, 21), 102.39m, "Visa ending in 1234"), Assert.Single(o.Charges));
        Assert.Equal(new Refund(D(2026, 12, 1), 4.85m, "Visa ending in 1234"), Assert.Single(o.Refunds));
    }

    [Fact]
    public void An_invoice_for_another_order_is_not_read()
    {
        Assert.Null(AmazonParsers.ParseInvoice(Invoice, "111-9999999-9999999"));
    }

    // ---- The order summary page (2026), as its labelled parts read. Shapes from the live page; values made up.

    private static InvoiceData Summary(string grandTotalLabel = "Grand Total:", params SummaryRow[] extra) => new()
    {
        OrderId = "111-0000000-0000002",
        OrderDate = "November 15, 2026",
        Payment = "Payment method Prime Visa •••• 1234 Earns 5% back on all items See terms and conditions View related transactions",
        Items =
        [
            new("Paper towels, 6 rolls", "/dp/B000000001?ref_=ppx_printOD_title", "Sold by: Amazon.com", "3", "$5.00", "Delivered November 17"),
            new("Shop vac filter", "/dp/B000000002?ref_=ppx_printOD_title", "Sold by: Example Parts Co", null, "$6.49", "Delivered November 17"),
        ],
        Summary =
        [
            new("Item(s) Subtotal:", "$21.49"),
            new("Shipping & Handling:", "$2.39"),
            new("Subscription saving:", "-$1.07"),
            new("Free Shipping:", "-$2.39"),
            new("Total before tax:", "$20.42"),
            new("Estimated tax to be collected:", "$0.81"),
            new(grandTotalLabel, "$21.23"),
            .. extra,
        ],
    };

    [Fact]
    public void Reads_the_order_summary_page()
    {
        var o = AmazonParsers.ParseInvoiceData(Summary(extra: new SummaryRow("FSA or HSA eligible: (inc. tax and shipping)", "$21.23")), "111-0000000-0000002")!;
        Assert.Equal(new DateOnly(2026, 11, 15), o.OrderDate);
        Assert.Equal(("Paper towels, 6 rolls", "Amazon.com", 3, 5.00m, "B000000001"), (o.Items[0].Title, o.Items[0].Seller, o.Items[0].Quantity, o.Items[0].UnitPrice, o.Items[0].ProductId));
        Assert.Equal(("Example Parts Co", 1, 6.49m), (o.Items[1].Seller, o.Items[1].Quantity, o.Items[1].UnitPrice));
        // Every negative row above the total is a discount; the FSA note below it isn't money.
        Assert.Equal((21.49m, 2.39m, 3.46m, 0.81m, 21.23m), (o.Subtotal, o.Shipping, o.Discount, o.Tax, o.Total));
        Assert.Equal(o.Total, o.Subtotal + o.Shipping - o.Discount + o.Tax);
        Assert.Equal("Prime Visa ending in 1234", o.Card);
        Assert.Equal(OrderStatus.Charged, Receipts.StatusOf(o));
        Assert.Empty(o.Refunds);
    }

    [Fact]
    public void An_estimated_total_is_not_charged_yet_and_a_hold_is_not_money()
    {
        var o = AmazonParsers.ParseInvoiceData(Summary("Estimated Grand Total:", new SummaryRow("Temporary hold:", "$24.41")), "111-0000000-0000002")!;
        Assert.Equal(21.23m, o.Total);
        Assert.Equal(OrderStatus.Open, Receipts.StatusOf(o));
    }

    [Fact]
    public void A_refund_row_is_a_refund_and_gift_cards_are_not_discounts()
    {
        var d = Summary(extra: new SummaryRow("Refund Total:", "$6.49"));
        d.Summary.Insert(4, new SummaryRow("Gift Card Amount:", "-$5.00"));
        var o = AmazonParsers.ParseInvoiceData(d, "111-0000000-0000002")!;
        Assert.Equal(3.46m, o.Discount);
        Assert.Equal(6.49m, Assert.Single(o.Refunds).Amount);
    }

    [Fact]
    public void Fees_and_gift_wrap_count_with_shipping()
    {
        var d = Summary() with
        {
            Summary =
            [
                new("Item(s) Subtotal:", "$100.00"), new("Shipping & Handling:", "$0.00"), new("Gift Wrap:", "$3.00"),
                new("Total before tax:", "$103.00"), new("Estimated tax to be collected:", "$7.00"),
                new("CA Electronic Waste Recycling Fee", "$2.00"), new("Grand Total:", "$112.00"),
            ],
        };
        var o = AmazonParsers.ParseInvoiceData(d, "111-0000000-0000002")!;
        Assert.Equal((5.00m, 7.00m), (o.Shipping, o.Tax));
        Assert.Equal(o.Total, o.Subtotal + o.Shipping - o.Discount + o.Tax);
    }

    [Fact]
    public void An_order_paid_with_points_still_costs_what_it_cost()
    {
        var d = Summary() with
        {
            Summary =
            [
                new("Item(s) Subtotal:", "$100.00"), new("Shipping & Handling:", "$0.00"), new("Total before tax:", "$100.00"),
                new("Estimated tax to be collected:", "$7.00"), new("Rewards Points:", "-$80.00"), new("Grand Total:", "$27.00"),
            ],
        };
        var o = AmazonParsers.ParseInvoiceData(d, "111-0000000-0000002")!;
        Assert.Equal((0m, 107.00m), (o.Discount, o.Total));
    }

    [Fact]
    public void An_order_summary_for_another_order_is_not_read()
    {
        Assert.Null(AmazonParsers.ParseInvoiceData(Summary(), "111-9999999-9999999"));
        Assert.Null(AmazonParsers.ParseInvoiceData(Summary() with { Items = [] }, "111-0000000-0000002"));
    }

    [Fact]
    public void Receipt_accounts_are_checked_daily()
    {
        var account = new AccountConfig { Id = "amazon", Kind = DocumentKind.Receipt };
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var due = SchedulePlanner.Decide(account, new ScheduleDefaults(), null, new ScheduleState(), now, TimeZoneInfo.Utc);
        Assert.Equal(PlannedRun.FullCheck, due.Run);
        var later = SchedulePlanner.Decide(account, new ScheduleDefaults(), null, new ScheduleState { LastFullCheckUtc = now.AddHours(-3) }, now, TimeZoneInfo.Utc);
        Assert.Equal(PlannedRun.None, later.Run);
    }

    [Fact]
    public void Order_token_names_the_file()
    {
        var account = new AccountConfig { Id = "amazon", Kind = DocumentKind.Receipt };
        Assert.Equal("2026-11-20-Amazon-111-0000000-0000001.pdf",
            FileNameTemplate.Render("{date:yyyy-MM-dd}-Amazon-{order}.pdf", account, D(2026, 11, 20), "111-0000000-0000001"));
        Assert.Equal("receipt", account.KindWord);
    }
}

/// <summary>Orders through the real runner and stores, with a site that returns what it's given.</summary>
public sealed class ReceiptFlowTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sd-rcpt-").FullName;

    public ReceiptFlowTests() => Environment.SetEnvironmentVariable("SD_TEST_LOGIN", """{"username":"u","password":"p"}""");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class OrderSite : ISiteFetcher
    {
        public string SiteId => "amazon";
        public string DisplayName => "Test store";
        public List<Func<SiteContext, FoundOrder>> Next { get; } = [];
        public SiteContext? Last { get; private set; }

        public Task<SiteResult> RunAsync(SiteContext ctx, CancellationToken ct = default)
        {
            Last = ctx;
            var orders = Next.Select(f => f(ctx)).ToList();
            Next.Clear();
            return Task.FromResult(new SiteResult { SignedIn = true, Orders = orders });
        }
    }

    private static FoundOrder Order(SiteContext ctx, string pdfText, decimal refund = 0)
    {
        var path = Path.Combine(ctx.WorkDir, $"{Guid.NewGuid():N}.pdf");
        File.WriteAllText(path, pdfText);
        return new FoundOrder
        {
            OrderNumber = "111-0000000-0000001", OrderDate = new(2026, 11, 20), Subtotal = 20m, Tax = 1.40m, Total = 21.40m,
            Items = [new FoundItem("Drill bits", "Amazon.com", 1, 12m), new FoundItem("Gloves", "Example Co", 2, 4m)],
            Charges = [new Charge(new(2026, 11, 21), 21.40m)],
            Refunds = refund > 0 ? [new Refund(new(2026, 12, 1), refund)] : [],
            InvoiceTempPath = path,
        };
    }

    private (AppServices S, AccountRunner Runner, OrderSite Site) Build()
    {
        var config = Path.Combine(_dir, "config.yaml");
        File.WriteAllText(config, $$"""
            documentsRoot: "{{_dir.Replace(Path.DirectorySeparatorChar, '/')}}/docs"
            accounts:
              - id: amazon
                site: amazon
                kind: receipt
                credential: env:SD_TEST_LOGIN
                folder: "Receipts/{year}"
                fileName: "{date:yyyy-MM-dd}-Amazon-{order}.pdf"
            """);
        var s = AppServices.Build(new AppPaths(config, Path.Combine(_dir, "data")), NullLoggerFactory.Instance);
        var site = new OrderSite();
        var sites = new Dictionary<string, ISiteFetcher>(StringComparer.OrdinalIgnoreCase) { [site.SiteId] = site };
        var runner = new AccountRunner(s.Config, s.Paths, sites, s.Secrets, s.Auth, s.Documents, s.Schedule, s.Actions, s.Notify, s.Links,
            TimeProvider.System, NullLoggerFactory.Instance, s.Receipts);
        return (s, runner, site);
    }

    [Fact]
    public async Task New_orders_are_recorded_and_filed_by_order_number()
    {
        var (s, runner, site) = Build();
        site.Next.Add(ctx => Order(ctx, "invoice v1"));
        var report = await runner.RunAsync(s.Account("amazon"), RunMode.Full);

        Assert.Equal(1, report.NewDocuments);
        var order = Assert.Single(await s.Receipts.GetAsync("amazon"));
        Assert.Equal(OrderStatus.Charged, order.Status);
        Assert.Equal(["111-0000000-0000001#1", "111-0000000-0000001#2"], order.Items.Select(i => i.Id));
        Assert.Equal(8m, order.Items[1].LineTotal);
        Assert.Equal(order.Total, order.Items.Sum(i => i.Amount));
        Assert.EndsWith(Path.Combine("Receipts", "2026", "2026-11-20-Amazon-111-0000000-0000001.pdf"), order.Path);
        Assert.Equal("invoice v1", File.ReadAllText(order.Path!));
        Assert.Empty(await s.Documents.GetAsync("amazon"));
        // The next run is told what's on record.
        await runner.RunAsync(s.Account("amazon"), RunMode.Full);
        Assert.Equal("111-0000000-0000001", Assert.Single(site.Last!.KnownOrders).OrderNumber);
    }

    [Fact]
    public async Task A_reread_with_a_refund_updates_the_order_and_keeps_the_old_invoice()
    {
        var (s, runner, site) = Build();
        site.Next.Add(ctx => Order(ctx, "invoice v1"));
        await runner.RunAsync(s.Account("amazon"), RunMode.Full);
        var first = Assert.Single(await s.Receipts.GetAsync("amazon"));
        first.Items[0].State = ItemState.Confirmed;
        await s.Receipts.SaveAsync(first);

        site.Next.Add(ctx => Order(ctx, "invoice v2", refund: 8.56m));
        var report = await runner.RunAsync(s.Account("amazon"), RunMode.Full);

        Assert.Equal(0, report.NewDocuments);
        Assert.Contains("1 updated", report.Summary);
        var order = Assert.Single(await s.Receipts.GetAsync("amazon"));
        Assert.Equal(8.56m, order.RefundTotal);
        Assert.Equal(order.Total - 8.56m, order.Items.Sum(i => i.Amount));
        Assert.Equal(ItemState.Confirmed, order.Items[0].State);           // what was decided about an item stays
        Assert.Equal("invoice v2", File.ReadAllText(order.Path!));
        var folder = Path.GetDirectoryName(order.Path!)!;
        var superseded = Assert.Single(Directory.GetFiles(folder, "*superseded*"));
        Assert.Equal("invoice v1", File.ReadAllText(superseded));

        // Reading the same invoice again changes nothing.
        site.Next.Add(ctx => Order(ctx, "invoice v2", refund: 8.56m));
        Assert.Contains("no new orders", (await runner.RunAsync(s.Account("amazon"), RunMode.Full)).Summary);
        Assert.Single(Directory.GetFiles(folder, "*superseded*"));
    }

    [Fact]
    public async Task A_refresh_keeps_decisions_on_matching_products_and_retires_removed_keys()
    {
        var (s, _, _) = Build();
        using var services = s;
        var account = s.Account("amazon");
        var recorder = new ReceiptRecorder(s.Config.DocumentsRoot, s.Receipts);
        var now = DateTimeOffset.UtcNow;
        FoundItem a = new("Paint", "Vendor", 1, 4m, "paint");
        FoundItem b = new("Gloves", "Vendor", 1, 8m, "gloves");
        FoundItem c = new("Brush", "Vendor", 1, 2m, "brush");
        var order = new FoundOrder { OrderNumber = "fixture-order", OrderDate = DateOnly.FromDateTime(now.DateTime), Items = [a, b] };
        var (_, initial) = await recorder.RecordAsync(account, order, now, false);
        var paint = initial.Items[0].Id;
        var gloves = initial.Items[1].Id;
        await s.Receipts.UpdateAsync(initial.Id, stored => stored.Items[0].State = ItemState.Confirmed);

        var (_, refreshed) = await recorder.RecordAsync(account, order with { Items = [b, a, c] }, now, false);
        Assert.Equal(gloves, refreshed.Items[0].Id);
        Assert.Equal(paint, refreshed.Items[1].Id);
        Assert.Equal(ItemState.Confirmed, refreshed.Items[1].State);

        // Delete the first line and add a duplicate. Neither ambiguous line inherits the decision.
        var (_, ambiguous) = await recorder.RecordAsync(account, order with { Items = [a, a, c] }, now, false);
        Assert.All(ambiguous.Items.Take(2), item => Assert.Equal(ItemState.New, item.State));
        Assert.DoesNotContain(ambiguous.Items, item => item.Id == paint || item.Id == gloves);
        Assert.Equal(refreshed.Items[2].Id, ambiguous.Items[2].Id);
    }

    [Fact]
    public async Task Refresh_preserves_confirmed_lines_when_merchant_metadata_is_incomplete()
    {
        var (s, _, _) = Build();
        using var services = s;
        var account = s.Account("amazon");
        var recorder = new ReceiptRecorder(s.Config.DocumentsRoot, s.Receipts);
        var now = DateTimeOffset.UtcNow;
        FoundItem paint = new("Paint", "Example Store", 1, 4m, "paint");
        FoundItem gloves = new("Gloves", "Example Store", 1, 8m, "gloves");
        FoundItem tape = new("Tape", "Example Store", 1, 2m, "tape");
        var order = new FoundOrder
        {
            OrderNumber = "fixture-order", OrderDate = DateOnly.FromDateTime(now.DateTime),
            Items = [paint, gloves, tape, tape],
        };
        var (_, initial) = await recorder.RecordAsync(account, order, now, false);
        await s.Receipts.UpdateAsync(initial.Id, stored =>
        {
            foreach (var item in stored.Items) item.State = ItemState.Confirmed;
        });

        var (_, refreshed) = await recorder.RecordAsync(account, order with
        {
            Items = [paint with { ProductId = null }, gloves with { Seller = "Example Store, Inc." }, tape, tape],
        }, now, false);

        Assert.Equal(initial.Items.Select(i => i.Id), refreshed.Items.Select(i => i.Id));
        Assert.Equal("paint", refreshed.Items[0].ProductId);
        Assert.All(refreshed.Items, item => Assert.Equal(ItemState.Confirmed, item.State));
    }

    [Fact]
    public async Task Failed_receipt_save_restores_the_previous_invoice()
    {
        var (s, _, _) = Build();
        using var services = s;
        var account = s.Account("amazon");
        var recorder = new ReceiptRecorder(s.Config.DocumentsRoot, s.Receipts);
        var now = DateTimeOffset.UtcNow;
        var pdf = Path.Combine(_dir, "test-invoice.pdf");
        var order = new FoundOrder
        {
            OrderNumber = "fixture-order", OrderDate = DateOnly.FromDateTime(now.DateTime),
            InvoiceTempPath = pdf, Total = 4m,
        };
        await File.WriteAllTextAsync(pdf, "original invoice");
        var (_, initial) = await recorder.RecordAsync(account, order, now, false);
        await File.WriteAllTextAsync(pdf, "updated invoice");
        // The invoice can move, but an existing directory prevents the JSON temp file from being written.
        Directory.CreateDirectory(s.Paths.File("receipts.json.tmp"));

        await Assert.ThrowsAnyAsync<Exception>(() => recorder.RecordAsync(account, order with { Total = 5m }, now, false));

        var saved = Assert.Single(await s.Receipts.GetAsync(account.Id));
        Assert.Equal(initial.Sha256, saved.Sha256);
        Assert.Equal("original invoice", await File.ReadAllTextAsync(saved.Path!));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(saved.Path!)!, "*superseded*"));
    }

    [Fact]
    public async Task Receipt_merge_waits_for_an_in_progress_classification_write()
    {
        var (s, _, _) = Build();
        using var services = s;
        var account = s.Account("amazon");
        var recorder = new ReceiptRecorder(s.Config.DocumentsRoot, s.Receipts);
        var now = DateTimeOffset.UtcNow;
        var order = new FoundOrder
        {
            OrderNumber = "fixture-order", OrderDate = DateOnly.FromDateTime(now.DateTime),
            Items = [new("Paint", "Vendor", 1, 4m, "paint")],
        };
        var (_, initial) = await recorder.RecordAsync(account, order, now, false);
        // Pause a write after it has read the persisted receipt, before it commits the decision.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var classification = Task.Run(() => s.Receipts.UpdateAsync(initial.Id, stored =>
        {
            entered.SetResult();
            release.Task.GetAwaiter().GetResult();
            stored.Items[0].State = ItemState.Confirmed;
        }));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var refresh = recorder.RecordAsync(account, order with { Tax = 1m }, now, false);
            // Hold the writer beyond the old lock timeout. A second write should still be waiting.
            Assert.NotSame(refresh, await Task.WhenAny(refresh, Task.Delay(TimeSpan.FromMilliseconds(2200))));
            release.SetResult();
            await classification;
            await refresh;
            var stored = Assert.Single(await s.Receipts.GetAsync(account.Id));
            Assert.Equal(1m, stored.Tax);
            Assert.Equal(ItemState.Confirmed, Assert.Single(stored.Items).State);
        }
        finally
        {
            release.TrySetResult();
            await classification;
        }
    }

    [Fact]
    public async Task Reprinting_an_unchanged_order_keeps_one_file()
    {
        // A printed invoice differs byte for byte each time; an unchanged order keeps its file.
        var (s, runner, site) = Build();
        site.Next.Add(ctx => Order(ctx, "invoice printed at 10:00"));
        await runner.RunAsync(s.Account("amazon"), RunMode.Full);
        site.Next.Add(ctx => Order(ctx, "invoice printed at 11:00"));
        await runner.RunAsync(s.Account("amazon"), RunMode.Full);

        var order = Assert.Single(await s.Receipts.GetAsync("amazon"));
        Assert.Equal("invoice printed at 10:00", File.ReadAllText(order.Path!));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(order.Path!)!));
    }

    [Fact]
    public async Task History_only_refresh_keeps_the_invoice_and_waits_for_assisted_details()
    {
        using var s = Build().Item1;
        var account = s.Account("amazon");
        var recorder = new ReceiptRecorder(s.Config.DocumentsRoot, s.Receipts);
        var now = DateTimeOffset.UtcNow;
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        var summary = new FoundOrder { OrderNumber = "fixture-order", OrderDate = day, Total = 12m, Charged = true, ListSignature = "list-1", DetailsPending = true };
        var (_, pending) = await recorder.RecordAsync(account, summary, now, false);
        Assert.True(pending.DetailsPending);
        Assert.Null(pending.Path);
        Assert.False(Receipts.NeedsReread(KnownOrder.From(pending), "list-1", day, now));
        Assert.True(Receipts.NeedsReread(KnownOrder.From(pending), "list-2", day, now));
        Assert.True(Receipts.NeedsReread(KnownOrder.From(pending), "list-1", day, now, retryPendingDetails: true));

        var path = Path.Combine(_dir, "fixture.pdf");
        await File.WriteAllTextAsync(path, "synthetic invoice");
        var detail = summary with { DetailsPending = false, Items = [new("Example item", null, 1, 12m)], InvoiceTempPath = path };
        var (updated, complete) = await recorder.RecordAsync(account, detail, now.AddMinutes(1), false);
        Assert.Equal(ReceiptOutcome.Updated, updated);
        Assert.False(complete.DetailsPending);
        Assert.False(Receipts.NeedsReread(KnownOrder.From(complete), "list-1", day.AddDays(10), now.AddDays(10), watchForUpdates: false));
        Assert.True(Receipts.NeedsReread(KnownOrder.From(complete), "list-2", day, now, watchForUpdates: false));

        var (_, failedRefresh) = await recorder.RecordAsync(account, summary with { ListSignature = "list-2", Total = 20m }, now.AddMinutes(2), false);
        Assert.True(failedRefresh.DetailsPending);
        Assert.Equal("list-2", failedRefresh.ListSignature);
        Assert.Equal(complete.LastReadUtc, failedRefresh.LastReadUtc);
        Assert.Equal(12m, failedRefresh.Total);
        Assert.Single(failedRefresh.Items);
        Assert.Equal("synthetic invoice", File.ReadAllText(failedRefresh.Path!));
    }

    [Fact]
    public async Task A_new_order_whose_file_is_already_there_replaces_it()
    {
        // The order's own file from before it was on record (here: its record was lost) is replaced, not kept beside as "(2)".
        var (s, runner, site) = Build();
        var folder = Path.Combine(_dir, "docs", "Receipts", "2026");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "2026-11-20-Amazon-111-0000000-0000001.pdf"), "an earlier printing");
        site.Next.Add(ctx => Order(ctx, "this printing"));
        await runner.RunAsync(s.Account("amazon"), RunMode.Full);

        var order = Assert.Single(await s.Receipts.GetAsync("amazon"));
        Assert.EndsWith("2026-11-20-Amazon-111-0000000-0000001.pdf", order.Path);
        Assert.Equal("this printing", File.ReadAllText(order.Path!));
        Assert.Single(Directory.GetFiles(folder));
        Assert.DoesNotContain((await s.Notify.ReadAsync()).Issues, i => i.Key.StartsWith("clash:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_year_backfill_asks_the_site_for_that_year_and_records_quietly()
    {
        var (s, runner, site) = Build();
        var ticks = new TickRunner(s.Config, s.Paths, runner, s.Documents, s.Schedule, s.Auth, s.Notify, s.Links, TimeProvider.System, TimeZoneInfo.Local, NullLogger<TickRunner>.Instance);
        site.Next.Add(ctx => Order(ctx, "old invoice"));

        var outcome = await ticks.FillGapsAsync(s.Account("amazon"), 2024, interactive: false);

        var range = Assert.Single(site.Last!.Backfill!);
        Assert.Equal((new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31)), (range.From, range.To));
        Assert.StartsWith("2024: ", outcome.Message);
        Assert.True(Assert.Single(await s.Receipts.GetAsync("amazon")).Backfilled);
        Assert.DoesNotContain((await s.Notify.ReadAsync()).Log, n => n.Notification.Title.Contains("new order"));
    }
}
