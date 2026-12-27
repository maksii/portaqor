using Portaqor.Calls;
using Portaqor.Files;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>What every store must do. The same tests run with the built-in one and with a replacement.</summary>
public abstract class TemporaryFileTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const int Piece = PostgresFileStore.PieceSize;

    private protected TestDatabase Database { get; private set; } = null!;

    private protected Guid Contact { get; } = Guid.NewGuid();

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Null for the built-in one.</summary>
    private protected abstract ITemporaryFileStore? Store { get; }

    public virtual async ValueTask InitializeAsync() => Database = await TestDatabase.CreateAsync(postgres);

    public virtual ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return Database.DisposeAsync();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(CheckedStream.HeadLength)]
    [InlineData(Piece - 1)]
    [InlineData(Piece)]
    [InlineData(Piece + 1)]
    [InlineData(3 * Piece + 17)]
    public async Task A_file_reaches_its_job_unchanged_and_can_be_read_again(int size)
    {
        await using var files = Create();
        var (name, content) = size < 5 ? ("a.txt", "a"u8.ToArray()) : ("Plan (1).pdf", TestContent.Pdf(size));

        var stored = await files.Incoming.StoreAsync(files.Call(Contact), TestFiles.Rule(3, ".pdf", ".txt"), name, "text/html", new MemoryStream(content), Token);
        var job = await files.AttachAsync(stored.Id);
        var file = await files.Incoming.OpenAsync(files.JobCall(job), stored.Id, Token);

        Assert.Equal((name, size < 5 ? "text/plain" : "application/pdf"), (file.Name, file.ContentType));
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(content), stored.Hash);
        Assert.Equal(content, await TestContent.ReadAsync(file));
        Assert.Equal(content, await TestContent.ReadAsync(file));
        Assert.Equal((long)size, await Database.ScalarAsync<long>("SELECT reserved_bytes FROM portaqor.temporary_file"));
    }

    [Fact]
    public async Task An_opened_file_cannot_be_reopened_after_expiry_even_before_the_sweep()
    {
        await using var files = Create();
        var stored = await StoreAsync(files, 10);
        var job = await files.AttachAsync(stored.Id);
        var file = await files.Incoming.OpenAsync(files.JobCall(job), stored.Id, Token);

        await files.EndJobAsync(job);

        await Assert.ThrowsAsync<PermanentJobException>(() => file.OpenReadAsync(Token));
        await files.Temporary.SweepAsync(Token);
        await AssertNothingIsLeftAsync(files);
    }

    [Fact]
    public async Task An_empty_file_is_a_file()
    {
        await using var files = Create();
        var stored = await files.Incoming.StoreAsync(files.Call(Contact), TestFiles.Rule(1, ".csv"), "empty.csv", null, new MemoryStream(), Token);
        var file = await files.Incoming.OpenAsync(files.JobCall(await files.AttachAsync(stored.Id)), stored.Id, Token);

        Assert.Empty(await TestContent.ReadAsync(file));
    }

    [Fact]
    public async Task Too_large_a_file_is_refused_during_the_upload_and_leaves_nothing()
    {
        await using var files = Create();
        var body = new GeneratedBody(50L * 1024 * 1024);

        var refusal = await Assert.ThrowsAsync<PortaqorException>(
            () => files.Incoming.StoreAsync(files.Call(Contact), TestFiles.Rule(2, ".pdf"), "large.pdf", null, body, Token));

        Assert.Equal(ErrorCode.TooLarge, refusal.Code);
        Assert.InRange(body.Position64, 2 * 1024 * 1024, 3 * 1024 * 1024);
        await AssertNothingIsLeftAsync(files);
    }

    [Fact]
    public async Task The_setting_limits_every_temporary_file()
    {
        await using var files = Create();
        const long limit = 25L * 1024 * 1024;
        var rule = TestFiles.Rule(100, ".pdf");

        var stored = await files.Incoming.StoreAsync(files.Call(Contact), rule, "a.pdf", null, new GeneratedBody(limit), Token);
        var refusal = await Assert.ThrowsAsync<PortaqorException>(() => files.Incoming.StoreAsync(files.Call(Contact), rule, "a.pdf", null, new GeneratedBody(limit + 1), Token));

        Assert.Equal(GeneratedBody.HashOf(limit), stored.Hash);
        Assert.Equal(ErrorCode.TooLarge, refusal.Code);
        Assert.Equal(1, await files.CountAsync());
    }

    [Fact]
    public async Task A_wrong_type_is_refused_before_it_takes_a_place()
    {
        await using var files = Create();
        var program = new byte[2 * Piece];
        "MZ"u8.CopyTo(program);

        foreach (var name in (string[])["a.pdf", "a.xlsx", "a.txt", "a.exe", "a.pdf.exe", "a"])
        {
            var refusal = await Assert.ThrowsAsync<PortaqorException>(() => files.Incoming.StoreAsync(
                files.Call(Contact), TestFiles.Rule(3, ".pdf", ".xlsx", ".txt"), name, "application/pdf", new MemoryStream(program), Token));
            Assert.Equal(ErrorCode.WrongType, refusal.Code);
        }

        await AssertNothingIsLeftAsync(files);
    }

    [Fact]
    public async Task A_zip_that_is_no_workbook_is_refused_at_its_end()
    {
        await using var files = Create();
        var rule = TestFiles.Rule(3, ".xlsx");

        var refusal = await Assert.ThrowsAsync<PortaqorException>(
            () => files.Incoming.StoreAsync(files.Call(Contact), rule, "a.xlsx", null, new MemoryStream(TestZip.Create("readme.txt", "xl/notes.xml")), Token));
        Assert.Equal(ErrorCode.WrongType, refusal.Code);
        await AssertNothingIsLeftAsync(files);

        await files.Incoming.StoreAsync(files.Call(Contact), rule, "a.xlsx", null, new MemoryStream(TestZip.Create("[Content_Types].xml", "xl/workbook.xml")), Token);
        Assert.Equal(1, await files.CountAsync());
    }

    [Fact]
    public async Task A_cancelled_upload_leaves_nothing()
    {
        await using var files = Create();
        using var cancel = new CancellationTokenSource();
        var body = new GeneratedBody(10L * Piece)
        {
            Before = async (position, _) =>
            {
                if (position > 3 * Piece) await cancel.CancelAsync();
            },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => files.Incoming.StoreAsync(files.Call(Contact), TestFiles.Rule(10, ".pdf"), "a.pdf", null, body, cancel.Token));

        await AssertNothingIsLeftAsync(files);
    }

    [Fact]
    public async Task An_upload_whose_connection_breaks_leaves_nothing_and_tells_why()
    {
        await using var files = Create();
        var body = new GeneratedBody(10L * Piece) { Before = (position, _) => position > 3 * Piece ? throw new IOException("The page went away.") : Task.CompletedTask };

        var failure = await Assert.ThrowsAsync<IOException>(
            () => files.Incoming.StoreAsync(files.Call(Contact), TestFiles.Rule(10, ".pdf"), "a.pdf", null, body, Token));

        Assert.Equal("The page went away.", failure.Message);
        await AssertNothingIsLeftAsync(files);
    }

    [Fact]
    public async Task An_upload_of_a_process_that_died_is_swept_after_an_hour()
    {
        await using var files = Create();
        var reached = new TaskCompletionSource();
        var body = new GeneratedBody(10L * Piece)
        {
            Before = async (position, token) =>
            {
                if (position <= 3 * Piece) return;
                reached.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            },
        };
        using var end = new CancellationTokenSource();
        var upload = files.Incoming.StoreAsync(files.Call(Contact), TestFiles.Rule(10, ".pdf"), "a.pdf", null, body, end.Token);
        await reached.Task.WaitAsync(Token);

        Assert.False(await files.Temporary.SweepAsync(Token));
        Assert.Equal(1, await files.CountAsync());
        Assert.Equal(60, await Database.ScalarAsync<double>("SELECT extract(epoch FROM delete_after - created_at)::float8 / 60 FROM portaqor.temporary_file"));

        await Database.ExecuteAsync("UPDATE portaqor.temporary_file SET delete_after = now()");
        await files.Temporary.SweepAsync(Token);
        await AssertNothingIsLeftAsync(files);

        await end.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload);
        await AssertNothingIsLeftAsync(files);
    }

    [Fact]
    public async Task An_upload_that_ends_after_its_hour_is_no_file()
    {
        await using var files = Create();
        var file = new NewFile(Guid.CreateVersion7(), "a.pdf", "application/pdf");
        var slot = await files.Temporary.ReserveAsync(files.Call(Contact), file, Piece, isScanned: false, Token);
        var content = TestContent.Pdf(Piece);
        await files.Temporary.SaveAsync(file.Id, new MemoryStream(content), Token);
        await Database.ExecuteAsync("UPDATE portaqor.temporary_file SET delete_after = now()");

        var refusal = await Assert.ThrowsAsync<PortaqorException>(
            () => files.Temporary.CompleteAsync(file.Id, slot, Piece, System.Security.Cryptography.SHA256.HashData(content), Token));

        Assert.Equal(ErrorCode.Unavailable, refusal.Code);
    }

    [Fact]
    public async Task The_content_goes_right_after_the_end_of_the_job_and_not_before()
    {
        await using var files = Create();
        var stored = await StoreAsync(files, 2 * Piece);
        var job = await files.AttachAsync(stored.Id);

        await files.Incoming.ReleaseAsync(stored.Id);
        Assert.Equal(1, await files.CountAsync());
        var file = await files.Incoming.OpenAsync(files.JobCall(job), stored.Id, Token);

        await files.EndJobAsync(job);
        await Assert.ThrowsAsync<PermanentJobException>(() => files.Incoming.OpenAsync(files.JobCall(job), stored.Id, Token));
        await files.Incoming.ReleaseAsync(stored.Id);

        await AssertNothingIsLeftAsync(files);
        var lost = await Assert.ThrowsAsync<PermanentJobException>(() => file.OpenReadAsync(Token));
        Assert.Contains("upload the file again", lost.Message, StringComparison.Ordinal);
        await files.Incoming.ReleaseAsync(stored.Id);
        await files.Incoming.DeleteAsync(stored.Id, Token);
    }

    [Fact]
    public async Task Without_a_release_the_sweep_deletes_the_file_of_an_ended_job()
    {
        await using var files = Create();
        var stored = await StoreAsync(files, Piece);
        await files.EndJobAsync(await files.AttachAsync(stored.Id));

        await new FileSweep(files.Temporary).RunBatchAsync(Token);

        await AssertNothingIsLeftAsync(files);
    }

    [Fact]
    public async Task A_file_ends_after_24_hours_whatever_its_job_does()
    {
        await using var files = Create();
        var stored = await StoreAsync(files, 100);
        Assert.Equal(1, await HoursAsync());
        var job = await files.AttachAsync(stored.Id);
        Assert.Equal(24, await HoursAsync());

        await Database.ExecuteAsync("UPDATE portaqor.temporary_file SET created_at = created_at - interval '1 day', delete_after = delete_after - interval '1 day'");
        var lost = await Assert.ThrowsAsync<PermanentJobException>(() => files.Incoming.OpenAsync(files.JobCall(job), stored.Id, Token));
        Assert.Contains("upload the file again", lost.Message, StringComparison.Ordinal);
        await files.Temporary.SweepAsync(Token);
        await AssertNothingIsLeftAsync(files);

        Task<double> HoursAsync() => Database.ScalarAsync<double>("SELECT extract(epoch FROM delete_after - created_at)::float8 / 3600 FROM portaqor.temporary_file");
    }

    [Fact]
    public async Task A_file_belongs_to_one_job()
    {
        await using var files = Create();
        var stored = await StoreAsync(files, 100);
        var job = await files.AttachAsync(stored.Id);
        // The unit of work of a job start can be sent again.
        await files.AttachAsync(stored.Id, job);

        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => files.AttachAsync(stored.Id))).Code);
        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => files.AttachAsync(Guid.CreateVersion7()))).Code);
        await Assert.ThrowsAsync<PermanentJobException>(() => files.Incoming.OpenAsync(files.JobCall(Guid.CreateVersion7()), stored.Id, Token));
    }

    [Fact]
    public async Task An_incomplete_or_unscanned_file_starts_no_job()
    {
        await using var files = Create();
        var call = files.Call(Contact);
        var (open, unscanned) = (new NewFile(Guid.CreateVersion7(), "a.pdf", "application/pdf"), new NewFile(Guid.CreateVersion7(), "b.pdf", "application/pdf"));
        await files.Temporary.ReserveAsync(call, open, 10, isScanned: false, Token);
        var slot = await files.Temporary.ReserveAsync(call, unscanned, 10, isScanned: true, Token);
        var content = TestContent.Pdf(10);
        await files.Temporary.SaveAsync(unscanned.Id, new MemoryStream(content), Token);
        await files.Temporary.CompleteAsync(unscanned.Id, slot, 10, System.Security.Cryptography.SHA256.HashData(content), Token);

        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => files.AttachAsync(open.Id))).Code);
        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => files.AttachAsync(unscanned.Id))).Code);
        await files.Temporary.MarkCleanAsync(unscanned.Id, Token);
        await files.AttachAsync(unscanned.Id);
    }

    [Fact]
    public async Task What_the_scanner_does_not_call_clean_goes_nowhere()
    {
        var scanners = new (Func<IncomingFile, CancellationToken, Task<bool>> Scan, ErrorCode Code)[]
        {
            (async (file, _) => (await TestContent.ReadAsync(file)).Length == 0, ErrorCode.WrongType),
            ((_, _) => throw new InvalidOperationException("broken"), ErrorCode.Unavailable),
            ((_, _) => Task.FromException<bool>(new HttpRequestException("down")), ErrorCode.Unavailable),
            // One that ignores its token.
            ((_, _) => new TaskCompletionSource<bool>().Task, ErrorCode.Unavailable),
            (async (_, token) => { await Task.Delay(Timeout.Infinite, token); return true; }, ErrorCode.Unavailable),
        };
        foreach (var (scan, code) in scanners)
        {
            await using var files = Create(new TestScanner(scan), ("Files:Scan", "00:00:01"));
            var rule = TestFiles.Rule(1, ".pdf");
            var body = TestContent.Pdf(1000);

            Assert.Equal(code, (await Assert.ThrowsAsync<PortaqorException>(
                () => files.Incoming.StoreAsync(files.Call(Contact), rule, "a.pdf", null, new MemoryStream(body), Token))).Code);
            Assert.Equal(code, (await Assert.ThrowsAsync<PortaqorException>(
                () => files.Incoming.ReceiveAsync(files.Call(Contact), rule, "a.pdf", null, new MemoryStream(body), Token))).Code);
            await AssertNothingIsLeftAsync(files);
        }
    }

    [Fact]
    public async Task A_file_that_expires_during_scanning_is_refused_and_removed()
    {
        await using var files = Create(new TestScanner(async (_, _) =>
        {
            await Database.ExecuteAsync("UPDATE portaqor.temporary_file SET delete_after = now()");
            return true;
        }));

        var refusal = await Assert.ThrowsAsync<PortaqorException>(() => StoreAsync(files, 10));

        Assert.Equal(ErrorCode.Unavailable, refusal.Code);
        await AssertNothingIsLeftAsync(files);
    }

    [Fact]
    public async Task A_clean_file_of_an_operation_is_a_copy_that_ends_with_the_call()
    {
        var scanned = new List<(string Name, string Type, int Size)>();
        await using var files = Create(new TestScanner(async (file, _) =>
        {
            scanned.Add((file.Name, file.ContentType, (await TestContent.ReadAsync(file)).Length));
            return true;
        }));
        var content = TestContent.Pdf(Piece + 5);

        var received = await files.Incoming.ReceiveAsync(files.Call(Contact), TestFiles.Rule(1, ".pdf"), "a.pdf", null, new MemoryStream(content), Token);

        Assert.Equal(("a.pdf", "application/pdf", content.Length), Assert.Single(scanned));
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(content), received.Hash);
        Assert.Equal(content, await TestContent.ReadAsync(received.File));
        await received.DisposeAsync();
        await AssertNothingIsLeftAsync(files);
    }

    [Fact]
    public async Task A_handler_can_give_its_file_to_a_job()
    {
        await using var files = Create();
        var content = TestContent.Pdf(Piece);
        var call = files.Call(Contact);
        await using var received = await files.Incoming.ReceiveAsync(call, TestFiles.Rule(3, ".pdf"), "a.pdf", null, new MemoryStream(content), Token);

        var copy = await files.Incoming.CopyAsync(call, TestFiles.Rule(1, ".pdf"), received.File, Token);

        Assert.Equal(received.Hash, copy.Hash);
        var file = await files.Incoming.OpenAsync(files.JobCall(await files.AttachAsync(copy.Id)), copy.Id, Token);
        Assert.Equal(content, await TestContent.ReadAsync(file));
    }

    [Fact]
    public async Task Every_limit_counts_files_from_their_first_byte()
    {
        await using var files = Create(settings: [("Files:PerContactMb", "3"), ("Files:PerSiteMb", "5"), ("Files:TotalMb", "7"), ("Files:FilesPerContact", "2")]);
        var (first, second, third) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        Assert.Null(await ReserveAsync(first, 2));
        Assert.Equal(ErrorCode.Limited, await ReserveAsync(first, 2));                      // 3 MB for a contact
        Assert.Null(await ReserveAsync(first, 1));
        Assert.Null(await ReserveAsync(second, 2));
        Assert.Equal(ErrorCode.Limited, await ReserveAsync(third, 1));                      // 5 MB for a site
        Assert.Null(await ReserveAsync(first, 1, "partners"));                              // Another site has its own.
        Assert.Null(await ReserveAsync(second, 1, "partners"));
        Assert.Equal(ErrorCode.Limited, await ReserveAsync(third, 1, "partners"));          // 7 MB in all
        await Database.ExecuteAsync("UPDATE portaqor.temporary_file SET reserved_bytes = 1");
        Assert.Equal(ErrorCode.Limited, await ReserveAsync(first, 1));                      // two files

        async Task<ErrorCode?> ReserveAsync(Guid contact, int mb, string site = "customers")
        {
            try
            {
                await files.Temporary.ReserveAsync(files.Call(contact, site), new NewFile(Guid.CreateVersion7(), "a.pdf", "application/pdf"), mb * 1024L * 1024L, false, Token);
                return null;
            }
            catch (PortaqorException exception)
            {
                return exception.Code;
            }
        }
    }

    [Fact]
    public async Task Simultaneous_uploads_cannot_pass_a_limit_together()
    {
        // Two instances on one database.
        await using var first = Create(settings: [("Files:PerContactMb", "4"), ("Files:MaxMb", "1")]);
        await using var second = Create(settings: [("Files:PerContactMb", "4"), ("Files:MaxMb", "1")]);

        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(async index =>
        {
            var files = index % 2 == 0 ? first : second;
            try
            {
                await files.Incoming.StoreAsync(files.Call(Contact), TestFiles.Rule(1, ".pdf"), "a.pdf", null, new GeneratedBody(1024 * 1024), Token);
                return (ErrorCode?)null;
            }
            catch (PortaqorException exception)
            {
                return exception.Code;
            }
        }));

        Assert.Equal(4, results.Count(code => code is null));
        Assert.Equal(20, results.Count(code => code is ErrorCode.Limited));
        Assert.Equal(4, await first.CountAsync());
    }

    [Fact]
    public async Task Simultaneous_uploads_cannot_pass_the_limit_of_a_site_or_of_the_deployment_together()
    {
        (string, string)[] settings = [("Files:MaxMb", "1"), ("Files:PerContactMb", "3"), ("Files:PerSiteMb", "3"), ("Files:TotalMb", "5")];
        await using var first = Create(settings: settings);
        await using var second = Create(settings: settings);

        // Every upload is of another contact, so only the site and the deployment can refuse it.
        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(async index =>
        {
            var files = index % 2 == 0 ? first : second;
            var site = index % 4 < 2 ? "customers" : "partners";
            try
            {
                await files.Incoming.StoreAsync(files.Call(Guid.NewGuid(), site), TestFiles.Rule(1, ".pdf"), "a.pdf", null, new GeneratedBody(1024 * 1024), Token);
                return (ErrorCode?)null;
            }
            catch (PortaqorException exception)
            {
                return exception.Code;
            }
        }));

        Assert.Equal(5, results.Count(code => code is null));
        Assert.Equal(19, results.Count(code => code is ErrorCode.Limited));
        Assert.Equal([2L, 3L], new[]
        {
            await Database.ScalarAsync<long>("SELECT count(*) FROM portaqor.temporary_file WHERE site = 'customers'"),
            await Database.ScalarAsync<long>("SELECT count(*) FROM portaqor.temporary_file WHERE site = 'partners'"),
        }.Order());
    }

    [Fact]
    public async Task All_visitors_share_a_part_of_the_site()
    {
        await using var files = Create(settings: [("Files:PerSiteMb", "10"), ("Files:MaxMb", "1")]);
        var rule = TestFiles.Rule(1, ".pdf");
        for (var i = 0; i < 2; i++) await StoreAsVisitorAsync();

        Assert.Equal(ErrorCode.Limited, (await Assert.ThrowsAsync<PortaqorException>(StoreAsVisitorAsync)).Code);
        await files.Incoming.StoreAsync(files.Call(Contact), rule, "a.pdf", null, new GeneratedBody(1024 * 1024), Token);
        Assert.Equal(2, await Database.ScalarAsync<long>("SELECT count(*) FROM portaqor.temporary_file WHERE owner_key = 'public' AND contact_id IS NULL"));

        Task StoreAsVisitorAsync() => files.Incoming.StoreAsync(
            files.Call(new Originator(OriginatorKind.Visitor)), rule, "a.pdf", null, new GeneratedBody(1024 * 1024), Token);
    }

    [Fact]
    public async Task A_name_is_stored_without_a_path_and_a_missing_name_is_refused()
    {
        await using var files = Create();
        var rule = TestFiles.Rule(1, ".pdf");
        var stored = await files.Incoming.StoreAsync(files.Call(Contact), rule, @"..\..\C:\temp\Plan" + "\u202E.pdf", null, new MemoryStream(TestContent.Pdf(10)), Token);

        Assert.Equal("Plan.pdf", stored.Name);
        var refusal = await Assert.ThrowsAsync<PortaqorException>(() => files.Incoming.StoreAsync(files.Call(Contact), rule, null, null, new MemoryStream(TestContent.Pdf(10)), Token));
        Assert.Equal(ErrorCode.Invalid, refusal.Code);
    }

    [Fact]
    public async Task A_closed_gate_stops_a_job_from_reading()
    {
        await using var files = Create();
        var stored = await StoreAsync(files, 10);
        var call = files.JobCall(await files.AttachAsync(stored.Id));
        var file = await files.Incoming.OpenAsync(call, stored.Id, Token);

        call.Gate.Close(new PortaqorException(ErrorCode.Denied, "Access has ended."));

        Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => file.OpenReadAsync(Token))).Code);
    }

    private protected TestFiles Create(IFileScanner? scanner = null, params (string Key, string Value)[] settings) => new(Database, Store, scanner, settings: settings);

    private protected Task<StoredFile> StoreAsync(TestFiles files, int size) =>
        files.Incoming.StoreAsync(files.Call(Contact), TestFiles.Rule(25, ".pdf"), "a.pdf", null, new MemoryStream(TestContent.Pdf(size)), Token);

    private protected virtual async Task AssertNothingIsLeftAsync(TestFiles files)
    {
        Assert.Equal((0, 0, 0), (await files.CountAsync(), await files.UsedSlotsAsync(), await files.ContentBytesAsync()));
    }
}
