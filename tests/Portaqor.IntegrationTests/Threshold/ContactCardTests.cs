using Microsoft.Extensions.DependencyInjection;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>Names of contacts that a handler asks for, on two instances of the whole product.</summary>
public sealed class ContactCardTests(PostgresFixture postgres)
{
    private static readonly Guid Caller = Guid.Parse("0c000000-0000-4000-8000-0000000000c1");
    private static readonly Guid Ada = Guid.Parse("0c000000-0000-4000-8000-0000000000a1");
    private static readonly Guid Ben = Guid.Parse("0c000000-0000-4000-8000-0000000000b2");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Many_contacts_are_read_with_one_request_and_nothing_reaches_the_database()
    {
        var many = Enumerable.Range(0, 300).Select(_ => Guid.NewGuid()).ToArray();
        await using var product = await StartAsync(site =>
        {
            foreach (var id in many) site.Dataverse.Add("contact", id, new { fullname = $"Marked {id:N}", emailaddress1 = $"{id:N}@marked.example" });
        });
        await WaitForCardsAsync(product);
        await NamesAsync(product, Ada);
        product.Dataverse.Requests.Clear();

        var names = await NamesAsync(product, [.. many, .. many, Ada, Guid.NewGuid()]);
        Assert.Equal(301, names.Count);
        Assert.Equal("Ada", names[Ada]);
        Assert.Equal($"Marked {many[0]:N} {many[0]:N}@marked.example", names[many[0]]);
        var read = Assert.Single(Reads(product));
        Assert.DoesNotContain(Ada.ToString(), read.DecodedAddress + read.Body, StringComparison.OrdinalIgnoreCase);
        // Only the columns of the registration are read.
        Assert.DoesNotContain("lastname", read.DecodedAddress + read.Body, StringComparison.Ordinal);

        product.Dataverse.Requests.Clear();
        Assert.Equal(300, (await NamesAsync(product, many)).Count);
        Assert.Empty(Reads(product));

        var stored = await Product.StoredAsync(product.Database);
        Assert.Contains("names", stored, StringComparison.Ordinal);
        Assert.DoesNotContain("Marked", stored, StringComparison.Ordinal);
        Assert.DoesNotContain("marked.example", stored, StringComparison.Ordinal);
        Assert.DoesNotContain("Marked", product.Logs.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_listener_connect_during_a_batch_refreshes_both_hits_and_pending_cards()
    {
        // Put the first connection exactly between sending the query and receiving its answer.
        await using var product = await StartAsync(listen: false);
        Assert.Equal("Ada", (await NamesAsync(product, Ada))[Ada]);
        product.Dataverse.Requests.Clear();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        product.Dataverse.Faults.Add(Fault.Until(release.Task), request => request.Table == "contact" && ReadsCardColumns(request) && sent.TrySetResult(), 1);
        var pending = NamesAsync(product, Ada, Ben);
        try
        {
            await sent.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            product.Dataverse.Update("contact", Ada, new { fullname = "Changed" });
            product.Services.GetRequiredService<ChangeSignal>().SetConnected(true);
            await WaitForCardsAsync(product);
        }
        finally
        {
            release.TrySetResult();
        }

        var cards = await pending;
        Assert.Equal("Changed", cards[Ada]);
        Assert.Equal("Ben", cards[Ben]);
        var reads = Reads(product);
        Assert.Equal(2, reads.Count);
        Assert.DoesNotContain(Ada.ToString(), reads[0].DecodedAddress, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Ada.ToString(), reads[1].DecodedAddress, StringComparison.OrdinalIgnoreCase);
        Assert.All(reads, read => Assert.Contains(Ben.ToString(), read.DecodedAddress, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_host_can_disable_retention_limit_lists_and_force_a_refresh_for_one_call()
    {
        await using var product = await StartAsync(register: p => p.ContactCards(new ContactCardOptions
        {
            Cache = false, MaxContacts = 2, BatchSize = 1,
        }, "fullname", "emailaddress1"));
        await WaitForCardsAsync(product);
        await NamesAsync(product, Ada);
        product.Dataverse.Requests.Clear();
        await NamesAsync(product, Ada, Ben);
        Assert.Equal(2, Reads(product).Count);
        product.Dataverse.Update("contact", Ada, new { fullname = "Changed" });
        Assert.Equal("Changed", (await NamesAsync(product, Ada))[Ada]);
        Assert.Equal(3, Reads(product).Count);
        Assert.Equal(500, (await SendAsync(product, "names", new { ids = new[] { Ada, Ben, Caller } })).Status);

        await using var cached = await StartAsync();
        await WaitForCardsAsync(cached);
        await NamesAsync(cached, Ada);
        cached.Dataverse.Update("contact", Ada, new { fullname = "Byron" });
        var answer = await PostAsync(cached, "names.fresh", new { ids = new[] { Ada } });
        Assert.Equal("Byron", answer.Json.GetString());
    }

    [Fact]
    public async Task Inactive_contacts_are_omitted_by_default()
    {
        await using var product = await StartAsync(site => site.Dataverse.Update("contact", Ada, new { statecode = 1 }));
        Assert.Equal([Ben], (await NamesAsync(product, Ada, Ben)).Keys);
    }

    [Fact]
    public async Task A_host_can_include_inactive_contacts()
    {
        await using var product = await StartAsync(site => site.Dataverse.Update("contact", Ada, new { statecode = 1 }),
            p => p.ContactCards(new ContactCardOptions { IncludeInactive = true }, "fullname", "emailaddress1"));
        Assert.Equal("Ada", (await NamesAsync(product, Ada))[Ada]);
    }

    [Fact]
    public async Task Active_only_cards_disappear_on_deactivation_on_every_instance_without_registering_the_status_column()
    {
        await using var product = await StartAsync(register: p => p.ContactCards(new ContactCardOptions { IncludeInactive = false }, "fullname", "emailaddress1"));
        await using var second = await product.StartAnotherAsync();
        await WaitForCardsAsync(product, second);
        foreach (var instance in new[] { product, second }) Assert.Equal("Ada", (await NamesAsync(instance, Ada, Ben))[Ada]);

        await PostAsync(product, "deactivate", new { id = Ada });

        Assert.Equal([Ben], (await NamesAsync(product, Ada, Ben)).Keys);
        await Eventually.TrueAsync(async () => (await NamesAsync(second, Ada, Ben)).Keys.SequenceEqual([Ben]));
    }

    [Fact]
    public async Task More_contacts_than_one_request_takes_are_read_with_as_few_as_possible()
    {
        var many = Enumerable.Range(0, 900).Select(_ => Guid.NewGuid()).ToArray();
        await using var product = await StartAsync(site =>
        {
            foreach (var id in many) site.Dataverse.Add("contact", id, new { fullname = "Somebody" });
        });
        await WaitForCardsAsync(product);
        product.Dataverse.Requests.Clear();

        Assert.Equal(900, (await NamesAsync(product, many)).Count);
        Assert.Equal(3, Reads(product).Count);
    }

    [Fact]
    public async Task An_erased_contact_is_gone_on_each_instance()
    {
        await using var product = await StartAsync();
        await using var second = await product.StartAnotherAsync();
        await WaitForCardsAsync(product, second);
        foreach (var instance in new[] { product, second }) Assert.Equal("Ada", (await NamesAsync(instance, Ada, Ben))[Ada]);

        product.Dataverse.Delete("contact", Ada);
        // Nobody has told Portaqor yet.
        Assert.Equal("Ada", (await NamesAsync(second, Ada))[Ada]);
        product.Dataverse.Requests.Clear();
        // As in a process of its own, which only the database connects with the others.
        await using (var command = await CommandAsync(product))
        {
            var (code, output) = await command.RunAsync("contact", "erase", $"{Ada}");
            Assert.True(code == 0, output);
        }

        foreach (var instance in new[] { product, second })
            await Eventually.TrueAsync(async () => (await NamesAsync(instance, Ada, Ben)).Keys.SequenceEqual([Ben]));
        // The others stay in memory.
        Assert.All(Reads(product), request => Assert.DoesNotContain($"{Ben}", request.DecodedAddress + request.Body, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("contact")]
    [InlineData("site")]
    public async Task A_reset_of_the_access_reads_the_contact_again_on_each_instance(string reset)
    {
        await using var product = await StartAsync();
        await using var second = await product.StartAnotherAsync();
        await WaitForCardsAsync(product, second);
        foreach (var instance in new[] { product, second }) Assert.Equal("Ada", (await NamesAsync(instance, Ada))[Ada]);

        product.Dataverse.Update("contact", Ada, new { fullname = "Ada Byron" });
        Assert.Equal("Ada", (await NamesAsync(second, Ada))[Ada]);
        await PostAsync(product, $"reset.{reset}", new { id = Ada });

        foreach (var instance in new[] { product, second })
            await Eventually.TrueAsync(async () => (await NamesAsync(instance, Ada))[Ada] == "Ada Byron");
    }

    [Fact]
    public async Task A_change_through_Portaqor_is_seen_at_once()
    {
        await using var product = await StartAsync();
        await using var second = await product.StartAnotherAsync();
        await WaitForCardsAsync(product, second);
        foreach (var instance in new[] { product, second }) Assert.Equal("Ada", (await NamesAsync(instance, Ada))[Ada]);

        await PostAsync(product, "rename", new { id = Ada });

        Assert.Equal("Renamed", (await NamesAsync(product, Ada))[Ada]);
        await Eventually.TrueAsync(async () => (await NamesAsync(second, Ada))[Ada] == "Renamed");
    }

    [Fact]
    public async Task Another_age_and_a_wrong_column_are_possible_and_refused()
    {
        await using var product = await StartAsync(register: p => p.ContactCards(TimeSpan.FromSeconds(1), "fullname", "emailaddress1"));
        await WaitForCardsAsync(product);
        Assert.Equal("Ada", (await NamesAsync(product, Ada))[Ada]);
        product.Dataverse.Update("contact", Ada, new { fullname = "Ada Byron" });
        await Eventually.TrueAsync(async () => (await NamesAsync(product, Ada))[Ada] == "Ada Byron");

        await using var wrong = await Product.BuildAsync(postgres, p => p.ContactCards("fullname", "smp_nickname"));
        var (code, output) = await wrong.RunAsync("check");
        Assert.Equal(1, code);
        Assert.Contains("ContactCards: 'contact' has no column 'smp_nickname'.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_registered_columns_or_with_an_empty_ID_the_call_fails()
    {
        await using var product = await StartAsync(register: _ => { });
        Assert.Equal(500, (await SendAsync(product, "names", new { ids = new[] { Ada } })).Status);
        Assert.Contains("Register the columns", product.Logs.ToString(), StringComparison.Ordinal);

        await using var other = await StartAsync();
        Assert.Empty(await NamesAsync(other));
        Assert.Equal(500, (await SendAsync(other, "names.wrong", new { count = 0 })).Status);
        Assert.Contains("An empty ID is no contact.", other.Logs.ToString(), StringComparison.Ordinal);
        Assert.Equal(500, (await SendAsync(other, "names.wrong", new { count = 5_001 })).Status);
        Assert.Contains("at most 5000 contacts", other.Logs.ToString(), StringComparison.Ordinal);
    }

    private static bool ReadsCardColumns(DataverseRequest request) =>
        (request.DecodedAddress + request.Body).Contains("emailaddress1", StringComparison.Ordinal);

    private static List<DataverseRequest> Reads(Product product) => [.. product.Dataverse.Requests.For("contact").Where(ReadsCardColumns)];

    // The listener's first connection invalidates hits and in-flight reads. Subscribe after
    // ContactCards so its reset completes before measuring cache hits or request counts.
    private static async Task WaitForCardsAsync(params Product[] instances)
    {
        foreach (var product in instances)
        {
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = product.Services.GetRequiredService<IChangeSignal>().Subscribe(Hints.Card, _ => { }, () => connected.TrySetResult());
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        }
    }

    private Task<Product> StartAsync(Action<ProductSite>? prepare = null, Action<PortaqorBuilder>? register = null, bool listen = true) => Product.StartAsync(postgres, p =>
    {
        (register ?? (p => p.ContactCards("fullname", "emailaddress1")))(p);
        p.Operation<People, Dictionary<Guid, string>>("names").WithoutRecord("The test asks for contacts.").Allow(Rule.SignedIn()).DiscardResult().Handle(async (context, input, cancel) =>
            (await context.Contacts.DescribeAsync(input.Ids, cancel)).ToDictionary(
                person => person.Key, person => $"{person.Value.Get<string>("fullname")} {person.Value.Get<string>("emailaddress1")}".Trim()));
        p.Operation<People, string>("names.fresh").WithoutRecord("A current contact card.").Allow(Rule.SignedIn()).DiscardResult()
            .Handle(async (context, input, cancel) => (await context.Contacts.DescribeAsync(input.Ids, TimeSpan.Zero, cancel))[input.Ids[0]].Get<string>("fullname")!);
        p.Operation<Amount, None>("names.wrong").WithoutRecord("The test asks for contacts.").Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
        {
            await context.Contacts.DescribeAsync(input.Count == 0 ? [Guid.Empty] : Enumerable.Range(0, input.Count).Select(_ => Guid.NewGuid()), cancel);
            return None.Value;
        });
        p.Operation<Person, None>("reset.contact").WithoutRecord("The test asks for contacts.").Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
        {
            await context.Access.ClearContactAsync(input.Id, cancel);
            return None.Value;
        });
        p.Operation<Person, None>("reset.site").WithoutRecord("The test asks for contacts.").Allow(Rule.SignedIn()).Handle(async (context, _, cancel) =>
        {
            await context.Access.ClearSiteAsync("customers", cancel);
            return None.Value;
        });
        p.Operation<Person, None>("deactivate").WithoutRecord("The test deactivates a contact.").Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
        {
            await context.AsApplication("test").UpdateAsync("contact", input.Id, new { statecode = 1 }, cancel);
            return None.Value;
        });
        p.Operation<Person, None>("rename").WithoutRecord("The test asks for contacts.").Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
        {
            await context.AsApplication("test").UpdateAsync("contact", input.Id, new { fullname = "Renamed" }, cancel);
            return None.Value;
        });
    }, new()
    {
        // Register the card subscriber before the listener starts, including on a second instance.
        Map = app => _ = app.Services.GetRequiredService<ContactCards>(),
        Without = listen ? [] : [typeof(ChangeListener)],
        Prepare = site =>
        {
            site.Dataverse.Add("contact", Caller, new { fullname = "Caller" });
            site.Dataverse.Add("contact", Ada, new { fullname = "Ada" });
            site.Dataverse.Add("contact", Ben, new { fullname = "Ben" });
            prepare?.Invoke(site);
        },
    });

    /// <summary>Another host on the same database that is not started.</summary>
    private Task<Product> CommandAsync(Product product) =>
        Product.BuildAsync(postgres, p => p.ContactCards("fullname"), new() { Database = product.Database, Sites = product.Sites });

    private static async Task<Dictionary<Guid, string>> NamesAsync(Product product, params Guid[] ids)
    {
        var answer = await PostAsync(product, "names", new { ids });
        return answer.Json.EnumerateObject().ToDictionary(person => Guid.Parse(person.Name), person => person.Value.GetString()!);
    }

    private static async Task<PageAnswer> PostAsync(Product product, string operation, object input)
    {
        var answer = await SendAsync(product, operation, input);
        Assert.True(answer.Status == 200, answer.Text);
        return answer;
    }

    private static Task<PageAnswer> SendAsync(Product product, string operation, object input) =>
        new PageCall(product.Url, "customers", product.Site.Portal.Url, product.Site.Portal.Token(Caller), $"operations/{operation}", input).SendAsync();

    private sealed record People(Guid[] Ids);

    private sealed record Amount(int Count);

    private sealed record Person(Guid Id);
}
