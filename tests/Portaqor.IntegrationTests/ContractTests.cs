using System.Diagnostics;
using System.Text.Json;
using Portaqor.Hosting;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests;

/// <summary>The contract file of a host, checked by the TypeScript compiler of the browser client, and what a page learns about a wrong name.</summary>
public sealed class ContractTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.Parse("0c000000-0000-4000-8000-0000000000a1");

    /// <summary>A page that uses each part of the contract with the real client.</summary>
    private const string Page = """
        import { createClient } from 'portaqor';
        import type { Contract } from './contract';

        const client = createClient<Contract>({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });
        const orderId = 'a';

        const order = await client.run('order.read', { orderId });
        export const title: string | undefined = order?.title;
        export const status: 'Open' | 'Closed' | undefined = order?.status;
        export const lines: number[] | undefined = order?.lines.map(line => line.count);
        export const file: File = await client.download('order.print', { orderId });
        await client.run('order.list');
        const job = await client.startJob('order.export', { orderId, format: 'Csv' });
        await job.sendInput('approval', { approved: true });
        export const count: number | undefined = (await job.finished()).result?.rows;
        export const copied: number | undefined = (await job.state()).data?.copied;
        export const clean = client.job<'order.clean'>('b');
        client.follow({ scopes: [{ name: 'order', key: orderId }] }, {
          onMessage(message) {
            if (message.type === 'order.changed') document.title = message.data.at;
            if (message.type === 'job.ended') document.title = message.data.jobId;
          },
          onState(change) {
            const name: 'editing' = change.name;
            document.title = name;
          },
        });
        export type StateName = keyof Contract['states'];
        const chat = client.mount({ scopes: [{ name: 'order', key: orderId }] }, {}).conversation('all');
        await chat.send({ text: 'ready' });
        export const pinned: boolean | undefined = chat.entries[0]?.data.pinned;
        """;

    /// <summary>What the pages of the sample do.</summary>
    private const string SamplePage = """
        import { createClient } from 'portaqor';
        import type { Contract } from './contract';

        const client = createClient<Contract>({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });
        const caseId = 'a';

        const found = await client.run('case.list', { search: 'pump', page: null });
        export const titles: (string | null)[] | undefined = found?.items.map(line => line.smp_title);
        const row = await client.run('case.read', { id: caseId });
        if (row) await client.run('case.update', { caseId, title: 'a', description: 'b', version: row['@version'] });
        export const files: number | undefined = (await client.run('case.files.list', { recordId: caseId }))?.items[0]?.size;
        export const file: File = await client.download('case.files.download', { recordId: caseId, fileId: 'b' });
        await client.run('case.files.upload', { recordId: caseId }, { file });
        const job = await client.startJob('orders.import', { accountId: 'a', dryRun: true }, { file });
        await job.sendInput('approval', { accepted: true });
        export const imported: number | undefined = (await job.finished()).result?.imported;
        client.mount({ scopes: [{ name: 'case', key: caseId }, { name: 'case-form', key: caseId }] }, {
          read: signal => client.run('case.viewers', { caseId }, { signal }),
          onData(viewers) { document.title = `${viewers?.count}`; },
          onMessage(message) { if (message.type === 'maintenance') document.title = message.data.startsAt; },
        });
        """;

    private static readonly string[] Pages = ["page.ts"];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    internal sealed record @default(string Name);

    [Fact]
    public async Task A_type_named_like_a_TypeScript_keyword_still_compiles()
    {
        using var folder = new Folder();
        await folder.WriteAsync("page.ts", Page);

        Assert.Equal((0, ""), await CheckAsync(folder, p =>
        {
            Register<OrderRead>(p);
            p.Operation<@default, None>("other").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
        }));
    }

    [Fact]
    public async Task A_renamed_input_property_breaks_the_type_check_of_the_page()
    {
        using var folder = new Folder();
        await folder.WriteAsync("page.ts", Page);

        Assert.Equal((0, ""), await CheckAsync(folder, Register<OrderRead>));

        var (code, output) = await CheckAsync(folder, Register<OrderReadRenamed>);
        Assert.NotEqual(0, code);
        Assert.Contains("page.ts(7,48): error TS2353", output, StringComparison.Ordinal);
        Assert.Contains("'orderId' does not exist", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("export const wrong: StateName = 'hidden';", "is not assignable to type '\"editing\"'")]
    [InlineData("export const leaked: Contract['states']['editing'] = { name: 'private' };", "is not assignable to type 'never'")]
    [InlineData("await chat.send({ message: 'ready' });", "'message' does not exist")]
    [InlineData("await client.run('order.raed', { orderId });", "'\"order.raed\"' is not assignable")]
    [InlineData("await client.run('order.read', {});", "Property 'orderId' is missing")]
    [InlineData("await client.run('order.read');", "Expected 2-3 arguments")]
    [InlineData("await client.run('order.list', { orderId });", "is not assignable to type 'never'")]
    [InlineData("await client.download('order.read', { orderId });", "is not assignable to parameter of type '\"order.print\"'")]
    [InlineData("await client.download('order.close', { orderId });", "is not assignable to parameter of type '\"order.print\"'")]
    [InlineData("await client.startJob('order.export', { orderId, format: 'Pdf' });", "is not assignable to type 'Format'")]
    [InlineData("await client.startJob('order.clean', { orderId });", "is not assignable to parameter of type 'never'")]
    [InlineData("export const old = (await job.state()).data?.sent;", "Property 'sent' does not exist on type 'Progress'")]
    [InlineData("await job.sendInput('refusal', { approved: true });", "is not assignable to parameter of type '\"approval\"'")]
    [InlineData("client.follow({ scopes: [{ name: 'region', key: 'a' }] }, {});", "is not assignable to type '\"order\"'")]
    public async Task Other_mistakes_of_a_page_are_found_too(string line, string expected)
    {
        using var folder = new Folder();
        await folder.WriteAsync("page.ts", $"{Page}\n{line}\n");

        var (code, output) = await CheckAsync(folder, Register<OrderRead>);

        Assert.NotEqual(0, code);
        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.Single(output.Split('\n'), text => text.Contains(": error ", StringComparison.Ordinal));
    }

    /// <summary>The program itself, as its developers run it, without a database, Dataverse or keys of a portal.</summary>
    [Fact]
    public async Task The_contract_of_the_sample_fits_the_client()
    {
        using var folder = new Folder();
        await folder.WriteAsync("page.ts", SamplePage);
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var settings = new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Development",
            ["ASPNETCORE_CONTENTROOT"] = Repository.PathOf("samples", "Sample.Host"),
            ["ConnectionStrings:Portaqor"] = "Host=127.0.0.1;Port=1;Database=none",
        };
        await using (var host = await ProductProcess.StartAsync(
            Repository.PathOf("samples", "Sample.Host", "bin", output.Parent!.Name, output.Name, "Sample.Host.dll"), settings,
            ["contract", "--out", folder.PathOf("contract.d.ts")], ready: null, name: "sample contract"))
        {
            var code = await host.WaitForExitAsync(TimeSpan.FromSeconds(60));
            Assert.True(code == 0, string.Join('\n', host.Output));
        }

        Assert.Equal((0, ""), await CompileAsync(folder));

        var contract = await File.ReadAllTextAsync(folder.PathOf("contract.d.ts"), Token);
        await folder.WriteAsync("contract.d.ts", contract.Replace("dryRun: boolean;", "check: boolean;", StringComparison.Ordinal));
        Assert.Contains("'dryRun' does not exist", (await CompileAsync(folder)).Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_can_generate_a_browser_contract_without_settings_files()
    {
        using var folder = new Folder();
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var file = folder.PathOf("contract.d.ts");
        await using var host = await ProductProcess.StartAsync(
            Repository.PathOf("samples", "Sample.Host", "bin", output.Parent!.Name, output.Name, "Sample.Host.dll"),
            new Dictionary<string, string?> { ["ASPNETCORE_ENVIRONMENT"] = "Production", ["ASPNETCORE_CONTENTROOT"] = Path.GetDirectoryName(file) },
            ["contract", "--out", file], ready: null, name: "offline contract");
        Assert.True(await host.WaitForExitAsync(TimeSpan.FromSeconds(60)) == 0, string.Join('\n', host.Output));
        Assert.Contains("export interface Contract", await File.ReadAllTextAsync(file, Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_a_state_that_allows_the_value_type_can_describe_it_to_a_page()
    {
        using var folder = new Folder();
        await folder.WriteAsync("page.ts", """
            import type { Contract } from './contract';
            export type Name = Contract['states']['editing']['name'];
            export const name: Name = "Ada";
            """);
        var result = await CheckAsync(folder, p =>
        {
            p.Scope("order").WithoutRecord("test").Allow(Rule.SignedIn());
            p.State<Editing>("editing", "order", new StateOptions { ExportValueType = true });
            p.ServerState<Progress>("secret", new StateOptions());
        });
        Assert.Equal((0, ""), result);
        var text = await File.ReadAllTextAsync(folder.PathOf("contract.d.ts"), Token);
        Assert.DoesNotContain("secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Progress", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Explicitly_exporting_a_server_state_is_rejected_before_writing_a_contract()
    {
        using var folder = new Folder();
        await using var product = await Product.BuildAsync(postgres, p =>
            p.ServerState<Progress>("secret", new StateOptions { ExportValueType = true }));
        var file = folder.PathOf("contract.d.ts");
        var error = await Assert.ThrowsAsync<PortaqorStartupException>(() => product.RunAsync("contract", "--out", file));
        Assert.Contains("ExportValueType", Assert.Single(error.Problems), StringComparison.Ordinal);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task A_contract_can_be_restricted_to_one_known_site()
    {
        using var folder = new Folder();
        await using var product = await Product.BuildAsync(postgres, Register<OrderRead>);
        var file = folder.PathOf("contract.d.ts");
        Assert.Equal(0, (await product.RunAsync("contract", "--site", "customers", "--out", file)).Code);
        var text = await File.ReadAllTextAsync(file, Token);
        Assert.Contains("order.read", text, StringComparison.Ordinal);
        Assert.Equal(2, (await product.RunAsync("contract", "--site", "nonexistent", "--out", file)).Code);
        Assert.Equal(text, await File.ReadAllTextAsync(file, Token));
    }

    [Fact]
    public async Task The_command_writes_the_same_file_again_and_says_when_it_cannot()
    {
        using var folder = new Folder();
        await using var product = await Product.BuildAsync(postgres, Register<OrderRead>);
        var file = folder.PathOf("contract.d.ts");

        Assert.Equal((0, $"Operations: 4, jobs: 2. Written to {file}."), Trim(await product.RunAsync("contract", "--out", file)));
        var first = await File.ReadAllBytesAsync(file, Token);
        Assert.Equal((byte)'/', first[0]);
        Assert.DoesNotContain((byte)'\r', first);
        Assert.Equal(0, (await product.RunAsync("contract", "--out", file)).Code);
        Assert.Equal(first, await File.ReadAllBytesAsync(file, Token));

        var (code, output) = await product.RunAsync("contract", "--out", folder.PathOf("missing", "contract.d.ts"));
        Assert.Equal(1, code);
        Assert.Contains("cannot be written", output, StringComparison.Ordinal);
        foreach (string[] arguments in new[] { ["contract"], ["contract", "--out"], ["contract", file], new[] { "contract", "--out", file, "more" } })
            Assert.Equal(2, (await product.RunAsync(arguments)).Code);
        Assert.Empty(product.Dataverse.Requests.All);
    }

    [Theory]
    [InlineData("operations/order.raed", "No operation 'order.raed' is registered.")]
    [InlineData("operations/order.export", "'order.export' is a job. Start it with startJob.")]
    [InlineData("operations/order.old", "Portaqor:Disabled switches the operation 'order.old' off.")]
    [InlineData("operations/notes.list", "Portaqor:Disabled switches the operation 'notes.list' off.")]
    [InlineData("explain/order.raed", "No operation 'order.raed' is registered.")]
    [InlineData("jobs/order.exprt", "No job 'order.exprt' is registered.")]
    [InlineData("jobs/order.read", "'order.read' is an operation. Call it with run.")]
    [InlineData("jobs/order.clean", "Pages cannot start the job 'order.clean', because its registration has no StartableByPages.")]
    public async Task In_Development_a_wrong_name_gets_a_clear_answer(string path, string expected)
    {
        await using var product = await StartAsync("Development");
        foreach (var (token, status, code) in new[] { (product.Site.Portal.Token(Ada), 403, "denied"), (null, 401, "sign_in") })
        {
            var answer = await SendAsync(product, path, token);
            Assert.Equal((status, code), (answer.Status, answer.Json.GetProperty("code").GetString()));
            Assert.Equal($"{expected} Only Development says this.", answer.Json.GetProperty("title").GetString());
        }
    }

    [Fact]
    public async Task In_Development_a_refusal_of_a_known_name_stays_as_it_is()
    {
        await using var product = await StartAsync("Development");
        var refused = await SendAsync(product, "operations/order.read", product.Site.Portal.Token(Ada));
        Assert.Equal(403, refused.Status);
        Assert.DoesNotContain("Development", refused.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Development", (await SendAsync(product, "operations/order.read", null)).Text, StringComparison.Ordinal);
        Assert.Contains("such a long name", (await SendAsync(product, $"operations/{new string('a', 300)}", null)).Text, StringComparison.Ordinal);
    }

    /// <summary>Strangers must not find out which names exist.</summary>
    [Fact]
    public async Task Elsewhere_a_wrong_name_answers_like_missing_access()
    {
        await using var product = await StartAsync("Production");
        foreach (var token in new[] { product.Site.Portal.Token(Ada), null })
        {
            var refused = Same(await SendAsync(product, "operations/order.read", token));
            foreach (var path in new[] { "operations/order.raed", "operations/order.export", "operations/order.old", "jobs/order.exprt", "jobs/order.clean" })
                Assert.Equal(refused, Same(await SendAsync(product, path, token)));
        }

        static string Same(PageAnswer answer) => $"{answer.Status} {answer.Text.Replace(answer.Json.GetProperty("reference").GetString()!, "", StringComparison.Ordinal)}";
    }

    [Fact]
    public async Task A_development_host_may_keep_names_private()
    {
        await using var product = await StartAsync("Development", hideHints: true);
        var caller = product.Site.Portal.Token(Ada);
        Assert.Equal((await SendAsync(product, "missing/order.read", caller)).Status, (await SendAsync(product, "explain/order.read", caller)).Status);
        foreach (var token in new[] { product.Site.Portal.Token(Ada), null })
        {
            var answer = await SendAsync(product, "operations/order.old", token);
            Assert.Equal(token is null ? 401 : 403, answer.Status);
            Assert.DoesNotContain("order.old", answer.Text, StringComparison.Ordinal);
        }
    }

    private Task<Product> StartAsync(string environment, bool hideHints = false) => Product.StartAsync(postgres, p =>
    {
        Register<OrderRead>(p);
        p.Operation<OrderRead, None>("order.old").WithoutRecord("For a test.").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
        p.Files("notes", "account").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.List);
    }, new()
    {
        EnvironmentName = environment,
        Settings = new Dictionary<string, string?> { ["Portaqor:Disabled:0"] = "order.old", ["Portaqor:Disabled:1"] = "notes", ["Portaqor:HideDevelopmentHints"] = hideHints.ToString() },
        Prepare = site => site.Dataverse.Add("contact", Ada, new { fullname = "Ada" }),
    });

    private static Task<PageAnswer> SendAsync(Product product, string path, string? token) =>
        new PageCall(product.Url, "customers", product.Site.Portal.Url, token, path, new { orderId = Guid.NewGuid() }).SendAsync();

    private static void Register<TInput>(PortaqorBuilder p) where TInput : class, IOrderInput
    {
        p.Operation<TInput, Order>("order.read").WithoutRecord("For a test.").Allow(Rule.Roles("Nobody")).Handle((_, _, _) => throw new NotSupportedException());
        p.Operation<TInput, OutgoingFile>("order.print").WithoutRecord("For a test.").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
        p.Operation<TInput, None>("order.close").WithoutRecord("For a test.").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
        p.Operation<None, Page<Order>>("order.list").WithoutRecord("For a test.").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
        p.Job<Export, Exported>("order.export").WithoutRecord("For a test.").Allow(Rule.SignedIn()).StartableByPages().Progress<Progress>().Input<Approval>("approval").Handle((_, _, _) => throw new NotSupportedException());
        p.Job<TInput, None>("order.clean").WithoutRecord("For a test.").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
        p.Scope("order").WithoutRecord("For a test.").Allow(Rule.SignedIn()).Conversations<Note>(20, TimeSpan.FromHours(1));
        p.Message<Changed>("order.changed", "order");
        p.State<Editing>("editing", "order", TimeSpan.FromMinutes(1));
    }

    /// <summary>Writes the contract of a host with these registrations beside the page, and checks both.</summary>
    private async Task<(int Code, string Output)> CheckAsync(Folder folder, Action<PortaqorBuilder> register)
    {
        await using (var product = await Product.BuildAsync(postgres, register))
        {
            var (code, output) = await product.RunAsync("contract", "--out", folder.PathOf("contract.d.ts"));
            Assert.True(code == 0, output);
        }

        return await CompileAsync(folder);
    }

    /// <summary>The page, its contract and the source of the client, with the strict options of the client.</summary>
    private static async Task<(int Code, string Output)> CompileAsync(Folder folder)
    {
        await folder.WriteAsync("tsconfig.json", JsonSerializer.Serialize(new
        {
            extends = Repository.PathOf("src", "client", "tsconfig.json"),
            compilerOptions = new
            {
                module = "ESNext",
                moduleResolution = "Bundler",
                paths = new { portaqor = new[] { Repository.PathOf("src", "client", "src", "index.ts") } },
                typeRoots = new[] { Repository.PathOf("src", "client", "node_modules", "@types") },
            },
            files = Pages,
            include = Array.Empty<string>(),
        }));
        var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = folder.PathOf() };
        foreach (var argument in new[] { Repository.PathOf("src", "client", "node_modules", "typescript", "bin", "tsc"), "--pretty", "false" }) start.ArgumentList.Add(argument);
        using var compiler = Process.Start(start)!;
        var errors = compiler.StandardError.ReadToEndAsync(Token);
        var text = await compiler.StandardOutput.ReadToEndAsync(Token);
        await compiler.WaitForExitAsync(Token);
        return (compiler.ExitCode, (text + await errors).Trim());
    }

    private static (int Code, string Output) Trim((int Code, string Output) result) => (result.Code, result.Output.Trim());

    private sealed class Folder : IDisposable
    {
        private readonly string _path = Directory.CreateTempSubdirectory("portaqor-contract-").FullName;

        public string PathOf(params string[] parts) => Path.Combine([_path, .. parts]);

        public Task WriteAsync(string name, string text) => File.WriteAllTextAsync(PathOf(name), text, Token);

        public void Dispose() => Directory.Delete(_path, recursive: true);
    }

    internal interface IOrderInput;

    internal sealed record OrderRead(Guid OrderId) : IOrderInput;

    /// <summary>As after a change in the host.</summary>
    internal sealed record OrderReadRenamed(Guid Id) : IOrderInput;

    internal enum Status { Open, Closed }

    internal enum Format { Csv, Excel }

    internal sealed record Order(string Title, Status Status, IReadOnlyList<Line> Lines);

    internal sealed record Line(int Count);

    internal sealed record Export(Guid OrderId, Format Format);

    internal sealed record Exported(int Rows);

    internal sealed record Progress(int Copied);

    internal sealed record Approval(bool Approved);

    internal sealed record Changed(DateTimeOffset At);

    internal sealed record Editing(string Name);

    internal sealed record Note(string Text, bool Pinned = false);
}
