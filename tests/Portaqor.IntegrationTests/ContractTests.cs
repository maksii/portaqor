using System.Diagnostics;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests;

/// <summary>The contract file of a host, checked by the TypeScript compiler of the browser client, and what a page learns about a wrong name.</summary>
public sealed class ContractTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.Parse("0c000000-0000-4000-8000-0000000000a1");

    /// <summary>A page that names an operation, a property of its input, a job, an answer, a message and a scope.</summary>
    private const string Page = """
        import type { Contract } from './contract';

        type Operations = Contract['operations'];
        type Jobs = Contract['jobs'];
        declare function run<K extends keyof Operations>(name: K, input: Operations[K]['input']): Promise<Operations[K]['result']>;
        declare function start<K extends keyof Jobs>(type: K, input: Jobs[K]['input']): Promise<Jobs[K]['result']>;

        const order = await run('order.read', { orderId: 'a' });
        export const title: string = order.title;
        export const status: 'Open' | 'Closed' = order.status;
        export const lines: number[] = order.lines.map(line => line.count);
        export const file: Blob = await run('order.print', { orderId: 'a' });
        await run('order.list', {});
        export const count: number = (await start('order.export', { orderId: 'a', format: 'Csv' })).rows;
        export const answer: Jobs['order.export']['inputs']['approval'] = { approved: true };
        export const changed: Contract['messages']['order.changed'] = { at: '2026-01-01T00:00:00Z' };
        export const scope: Contract['scopes'] = 'order';
        export const editing: Contract['states']['editing'] = { name: 'Ada' };
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_renamed_input_property_breaks_the_type_check_of_the_page()
    {
        using var folder = new Folder();
        await folder.WriteAsync("page.ts", Page);

        Assert.Equal((0, ""), await CheckAsync(folder, Register<OrderRead>));

        var (code, output) = await CheckAsync(folder, Register<OrderReadRenamed>);
        Assert.NotEqual(0, code);
        Assert.Contains("page.ts(8,41): error TS2353", output, StringComparison.Ordinal);
        Assert.Contains("'orderId' does not exist", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("await run('order.raed', { orderId: 'a' });", "'\"order.raed\"' is not assignable")]
    [InlineData("await run('order.read', {});", "Property 'orderId' is missing")]
    [InlineData("await run('order.list', { orderId: 'a' });", "is not assignable to type 'never'")]
    [InlineData("await start('order.export', { orderId: 'a', format: 'Pdf' });", "is not assignable to type 'Format'")]
    [InlineData("await start('order.clean', { orderId: 'a' });", "is not assignable to parameter of type 'never'")]
    [InlineData("export const other: Contract['scopes'] = 'region';", "is not assignable to type '\"order\"'")]
    public async Task Other_mistakes_of_a_page_are_found_too(string line, string expected)
    {
        using var folder = new Folder();
        await folder.WriteAsync("page.ts", $"{Page}\n{line}\n");

        var (code, output) = await CheckAsync(folder, Register<OrderRead>);

        Assert.NotEqual(0, code);
        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.Single(output.Split('\n'), text => text.Contains(": error ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_command_writes_the_same_file_again_and_says_when_it_cannot()
    {
        using var folder = new Folder();
        await using var product = await Product.BuildAsync(postgres, Register<OrderRead>);
        var file = folder.PathOf("contract.d.ts");

        Assert.Equal((0, $"Operations: 3, jobs: 2. Written to {file}."), Trim(await product.RunAsync("contract", "--out", file)));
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

    private Task<Product> StartAsync(string environment) => Product.StartAsync(postgres, p =>
    {
        Register<OrderRead>(p);
        p.Operation<OrderRead, None>("order.old").WithoutRecord("For a test.").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
        p.Files("notes", "account").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.List);
    }, new()
    {
        EnvironmentName = environment,
        Settings = new Dictionary<string, string?> { ["Portaqor:Disabled:0"] = "order.old", ["Portaqor:Disabled:1"] = "notes" },
        Prepare = site => site.Dataverse.Add("contact", Ada, new { fullname = "Ada" }),
    });

    private static Task<PageAnswer> SendAsync(Product product, string path, string? token) =>
        new PageCall(product.Url, "customers", product.Site.Portal.Url, token, path, new { orderId = Guid.NewGuid() }).SendAsync();

    private static void Register<TInput>(PortaqorBuilder p) where TInput : class, IOrderInput
    {
        p.Operation<TInput, Order>("order.read").WithoutRecord("For a test.").Allow(Rule.Roles("Nobody")).Handle((_, _, _) => throw new NotSupportedException());
        p.Operation<TInput, OutgoingFile>("order.print").WithoutRecord("For a test.").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
        p.Operation<None, Page<Order>>("order.list").WithoutRecord("For a test.").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
        p.Job<Export, Exported>("order.export").WithoutRecord("For a test.").Allow(Rule.SignedIn()).StartableByPages().Input<Approval>("approval").Handle((_, _, _) => throw new NotSupportedException());
        p.Job<TInput, None>("order.clean").WithoutRecord("For a test.").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
        p.Scope("order").WithoutRecord("For a test.").Allow(Rule.SignedIn());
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

        var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = folder.PathOf() };
        foreach (var argument in new[]
        {
            Repository.PathOf("src", "client", "node_modules", "typescript", "bin", "tsc"), "--noEmit", "--strict", "--exactOptionalPropertyTypes", "--pretty", "false",
            "--target", "es2024", "--module", "esnext", "--moduleResolution", "bundler", "--lib", "es2024,dom", "page.ts",
        }) start.ArgumentList.Add(argument);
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

    internal sealed record Approval(bool Approved);

    internal sealed record Changed(DateTimeOffset At);

    internal sealed record Editing(string Name);
}
