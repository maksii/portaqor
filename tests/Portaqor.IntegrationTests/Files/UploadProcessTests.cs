using System.Net;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>Uploads through two programs of their own: together they keep the limits, and one that is killed leaves nothing that counts for long.</summary>
public sealed class UploadProcessTests(PostgresFixture postgres)
{
    private const int Mb = 1024 * 1024;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Simultaneous_uploads_on_two_processes_cannot_pass_a_limit_together()
    {
        await using var world = await NoteWorld.StartAsync(postgres, settings: [("Files:PerContactMb", "3"), ("Files:PerSiteMb", "5")]);
        var settings = NoDiskTests.Settings(world);
        // So that a job can take a file of one megabyte and no more, and the space of each is known.
        settings["FileHost:ImportMb"] = "1";
        // No worker: the files of the jobs that were accepted stay.
        settings["Portaqor:Workers:Roles:0"] = "Api";
        await using var first = await StartAsync(settings);
        await using var second = await StartAsync(settings);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });

        var answers = await Task.WhenAll(Enumerable.Range(0, 24).Select(async index =>
        {
            var contact = index % 4 < 2 ? world.Ada : world.Bob;
            using var request = Import(world, index % 2 == 0 ? first.Url : second.Url, contact, new GeneratedBody(Mb));
            using var response = await http.SendAsync(request, Token);
            return (Contact: contact, (await PageAnswer.ReadAsync(response)).Outcome);
        }));

        Assert.All(answers, answer => Assert.Contains(answer.Outcome, (string[])["202 ", "429 limited"]));
        // Five for the site, and at most three of them for one contact.
        var accepted = answers.Where(answer => answer.Outcome == "202 ").ToList();
        Assert.Equal(5, accepted.Count);
        Assert.All(accepted.CountBy(answer => answer.Contact), group => Assert.InRange(group.Value, 1, 3));
        Assert.Equal("5 5 5", await world.QueryAsync<string>(
            "SELECT concat_ws(' ', count(*), sum(reserved_bytes)::bigint / 1048576, (SELECT count(*) FROM portaqor.job)) FROM portaqor.temporary_file"));
    }

    [Fact]
    public async Task A_process_that_is_killed_during_an_upload_for_a_job_leaves_no_job_and_the_page_can_send_it_again()
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        var settings = NoDiskTests.Settings(world);
        await using var first = await StartAsync(settings);
        await using var second = await StartAsync(settings);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = PageWorld.NewKey();
        var body = new GeneratedBody(4 * Mb) { Before = async (position, cancellationToken) => { if (position >= 2 * Mb) await held.Task.WaitAsync(cancellationToken); } };
        using var lost = Import(world, first.Url, world.Ada, body, key);
        var sending = http.SendAsync(lost, Token);
        await Eventually.PassesAsync(async () => Assert.True(await world.QueryAsync<long>("SELECT count(*) FROM portaqor.temporary_file_piece") >= 2));

        await first.KillAsync();
        held.SetResult();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => sending);

        // Nothing was accepted. The unfinished copy stays reserved, and nothing can read it.
        Assert.Equal("0 0 1", await world.QueryAsync<string>(
            "SELECT concat_ws(' ', (SELECT count(*) FROM portaqor.job), (SELECT count(*) FROM portaqor.request_key), (SELECT count(*) FROM portaqor.temporary_file WHERE completed_at IS NULL AND job_id IS NULL))"));
        using var again = Import(world, second.Url, world.Ada, new GeneratedBody(4 * Mb), key);
        using var response = await http.SendAsync(again, Token);
        Assert.Equal(202, (await PageAnswer.ReadAsync(response)).Status);
        await Eventually.PassesAsync(async () => Assert.Equal($"succeeded {4 * Mb}", await world.QueryAsync<string>("SELECT concat_ws(' ', state, result) FROM portaqor.job")));

        // It goes after one hour, which is over now.
        Assert.InRange(await world.QueryAsync<double>("SELECT extract(epoch FROM delete_after - created_at)::float8 FROM portaqor.temporary_file WHERE completed_at IS NULL"), 3500, 3700);
        await world.QueryAsync<Guid>("UPDATE portaqor.temporary_file SET delete_after = now() WHERE completed_at IS NULL RETURNING id");
        await Eventually.PassesAsync(async () => Assert.Equal("0 0 0", await world.QueryAsync<string>(
            "SELECT concat_ws(' ', (SELECT count(*) FROM portaqor.temporary_file), (SELECT count(file_id) FROM portaqor.temporary_file_slot), (SELECT count(*) FROM portaqor.temporary_file_piece))")),
            TimeSpan.FromSeconds(40));
    }

    [Fact]
    public async Task A_process_that_is_killed_while_a_note_is_uploaded_never_makes_a_second_note()
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        var settings = NoDiskTests.Settings(world);
        await using var first = await StartAsync(settings);
        await using var second = await StartAsync(settings);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = PageWorld.NewKey();
        var body = new GeneratedBody(3 * Mb)
        {
            Before = async (position, cancellationToken) =>
            {
                if (position >= 5 * Mb / 2) await held.Task.WaitAsync(cancellationToken);
            },
        };
        using var lost = Upload(world, first.Url, body, key);
        var sending = http.SendAsync(lost, Token);
        await Eventually.TrueAsync(() => world.Dataverse.Requests.All.Any(request => request.DecodedAddress.Contains("UploadBlock", StringComparison.Ordinal)), what: "the first block");

        await first.KillAsync();
        held.SetResult();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => sending);

        // First nobody knows whether the work still runs, and after its time limit that nobody will ever know.
        Assert.Equal("409 in_progress", await SendAsync(key));
        await world.QueryAsync<Guid>("UPDATE portaqor.request_key SET deadline_at = now() - interval '1 second' RETURNING owner");
        Assert.Equal("409 outcome_unknown", await SendAsync(key));
        Assert.Equal((0, 0L), await world.CountAsync());
        // The page asks what is there, and uploads again as a new request.
        Assert.Equal("200", await SendAsync(PageWorld.NewKey()));
        Assert.Equal((1, 0L), await world.CountAsync());

        async Task<string> SendAsync(string with)
        {
            using var request = Upload(world, second.Url, new GeneratedBody(3 * Mb), with);
            using var response = await http.SendAsync(request, Token);
            return (await PageAnswer.ReadAsync(response)).Outcome;
        }
    }

    private static Task<ProductProcess> StartAsync(Dictionary<string, string?> settings) => ProductProcess.StartAsync(Path.Combine(NoDiskTests.Program, "FileHost.dll"), settings);

    private static HttpRequestMessage Import(NoteWorld world, Uri host, Guid contact, Stream body, string? key = null) =>
        Request(world, host, contact, "jobs/case.import", body, key);

    private static HttpRequestMessage Upload(NoteWorld world, Uri host, Stream body, string key) =>
        Request(world, host, world.Ada, "operations/case.files.upload", body, key);

    private static HttpRequestMessage Request(NoteWorld world, Uri host, Guid contact, string path, Stream body, string? key)
    {
        var request = world.Request(host, contact, path, NoteWorld.Form(new { recordId = world.Case }, "a.pdf", new StreamedContent(body)));
        if (key is null) return request;
        request.Headers.Remove("Idempotency-Key");
        request.Headers.Add("Idempotency-Key", key);
        return request;
    }
}
