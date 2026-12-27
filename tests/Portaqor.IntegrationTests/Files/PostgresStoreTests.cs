using Portaqor.Files;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>The built-in store.</summary>
public sealed class PostgresStoreTests(PostgresFixture postgres) : TemporaryFileTests(postgres)
{
    private protected override ITemporaryFileStore? Store => null;

    [Fact]
    public async Task Without_a_free_slot_an_upload_is_told_to_come_later()
    {
        await using var files = Create();
        await Database.ExecuteAsync(
            """
            WITH f AS (
                INSERT INTO portaqor.temporary_file (id, environment, site, owner_key, slot, reserved_bytes, name, content_type, scan, delete_after)
                SELECT gen_random_uuid(), 'other', 'other', 'other', slot, 1, 'a', 'b', 'none', now() + interval '1 hour'
                  FROM portaqor.temporary_file_slot WHERE slot <> 137
                RETURNING id, slot
            )
            UPDATE portaqor.temporary_file_slot s SET file_id = f.id FROM f WHERE s.slot = f.slot
            """);

        await StoreAsync(files, 10);
        var refusal = await Assert.ThrowsAsync<PortaqorException>(() => StoreAsync(files, 10));

        Assert.Equal((ErrorCode.Unavailable, TimeSpan.FromSeconds(10)), (refusal.Code, refusal.RetryAfter));
        Assert.Equal(137, await Database.ScalarAsync<short>("SELECT slot FROM portaqor.temporary_file WHERE site = 'customers'"));
        Assert.Equal(256, await files.CountAsync());
    }

    /// <summary>
    /// A sweep holds the row of a free slot while it empties late content out of it, for as long as somebody else reads that table. Reservations follow
    /// each other, so one that waited for this slot would hold up every upload.
    /// </summary>
    [Fact]
    public async Task An_upload_passes_over_a_slot_that_is_being_emptied()
    {
        await using var files = Create();
        await using var connection = await Database.Source.OpenConnectionAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM portaqor.temporary_file_slot WHERE slot = 0 FOR UPDATE";
        await command.ExecuteNonQueryAsync(Token);

        await StoreAsync(files, 10).WaitAsync(TimeSpan.FromSeconds(10), Token);

        Assert.Equal(1, await Database.ScalarAsync<short>("SELECT slot FROM portaqor.temporary_file"));
    }

    [Fact]
    public async Task Simultaneous_uploads_never_share_a_slot()
    {
        await using var files = Create(settings: ("Files:FilesPerContact", "40"));

        await Task.WhenAll(Enumerable.Range(0, 30).Select(index => files.Incoming.StoreAsync(
            files.Call(Contact), TestFiles.Rule(1, ".pdf"), "a.pdf", null, new MemoryStream(TestContent.Pdf(1000 + index)), Token)));

        Assert.Equal(30, await Database.ScalarAsync<long>("SELECT count(DISTINCT slot) FROM portaqor.temporary_file"));
        Assert.Equal(30, await files.UsedSlotsAsync());
    }

    [Fact]
    public async Task Content_that_arrives_after_the_end_is_deleted_too()
    {
        await using var files = Create();
        var stored = await StoreAsync(files, 10);
        var slot = await Database.ScalarAsync<short>("SELECT slot FROM portaqor.temporary_file");
        await files.Incoming.DeleteAsync(stored.Id, Token);
        await AssertNothingIsLeftAsync(files);

        // A piece that was on its way when the file ended.
        await Database.ExecuteAsync(
            $"INSERT INTO {PostgresFileStore.Table(slot)} (slot, file_id, number, bytes) VALUES ($1, $2, 0, $3)", slot, stored.Id, new byte[100_000]);
        Assert.True(await files.ContentBytesAsync() > 0);
        await files.Temporary.SweepAsync(Token);

        await AssertNothingIsLeftAsync(files);
    }

    [Fact]
    public async Task Late_content_of_another_file_is_never_read()
    {
        await using var files = Create();
        var stored = await StoreAsync(files, 10);
        var slot = await Database.ScalarAsync<short>("SELECT slot FROM portaqor.temporary_file");
        await Database.ExecuteAsync(
            $"INSERT INTO {PostgresFileStore.Table(slot)} (slot, file_id, number, bytes) VALUES ($1, gen_random_uuid(), 0, $2), ($1, gen_random_uuid(), 1, $2)", slot, new byte[10]);

        var file = await files.Incoming.OpenAsync(files.JobCall(await files.AttachAsync(stored.Id)), stored.Id, Token);

        Assert.Equal(TestContent.Pdf(10), await TestContent.ReadAsync(file));
    }

    [Fact]
    public async Task A_slot_in_use_is_never_emptied()
    {
        await using var files = Create();
        var stored = await StoreAsync(files, 10);
        var slot = await Database.ScalarAsync<short>("SELECT slot FROM portaqor.temporary_file");
        var store = new PostgresFileStore(Database);

        // Its time is not over, it is not that file's slot, and it is not free.
        Assert.False(await store.ReleaseAsync(slot, stored.Id, Token));
        Assert.False(await store.ReleaseAsync(slot, Guid.NewGuid(), Token));
        Assert.False(await store.ReleaseAsync(slot, null, Token));

        var file = await files.Incoming.OpenAsync(files.JobCall(await files.AttachAsync(stored.Id)), stored.Id, Token);
        Assert.Equal(TestContent.Pdf(10), await TestContent.ReadAsync(file));
    }

    [Fact]
    public async Task A_slot_that_somebody_reads_is_released_later()
    {
        await using var files = Create();
        var stored = await StoreAsync(files, 10);
        var slot = await Database.ScalarAsync<short>("SELECT slot FROM portaqor.temporary_file");
        await using (var connection = await Database.Source.OpenConnectionAsync(Token))
        await using (var transaction = await connection.BeginTransactionAsync(Token))
        {
            // Like pg_dump.
            await using var command = connection.CreateCommand();
            command.CommandText = $"LOCK TABLE {PostgresFileStore.Table(slot)} IN ACCESS SHARE MODE";
            await command.ExecuteNonQueryAsync(Token);

            await files.Incoming.DeleteAsync(stored.Id, Token);
            Assert.Equal((1, 1), (await files.CountAsync(), await files.UsedSlotsAsync()));
        }

        await files.Temporary.SweepAsync(Token);
        await AssertNothingIsLeftAsync(files);
    }

    [Theory]
    [InlineData("DELETE FROM {0} WHERE number = 1")]
    [InlineData("DELETE FROM {0} WHERE number = 2")]
    [InlineData("UPDATE {0} SET bytes = set_byte(bytes, 5, get_byte(bytes, 5) # 1) WHERE number = 1")]
    [InlineData("UPDATE {0} SET bytes = bytes || decode('01', 'hex') WHERE number = 1")]
    [InlineData("TRUNCATE {0}")]
    public async Task A_file_with_lost_or_changed_content_is_never_taken_for_whole(string damage)
    {
        await using var files = Create();
        var stored = await StoreAsync(files, (2 * PostgresFileStore.PieceSize) + 100);
        var call = files.JobCall(await files.AttachAsync(stored.Id));
        var file = await files.Incoming.OpenAsync(call, stored.Id, Token);
        await using var content = await file.OpenReadAsync(Token);
        Assert.Equal(1000, await content.ReadAsync(new byte[1000], Token));

        var slot = await Database.ScalarAsync<short>("SELECT slot FROM portaqor.temporary_file");
        await Database.ExecuteAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, damage, PostgresFileStore.Table(slot)));

        var lost = await Assert.ThrowsAsync<PermanentJobException>(() => TestContent.ReadAsync(content));
        Assert.Contains("upload the file again", lost.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<PermanentJobException>(async () => await TestContent.ReadAsync(await files.Incoming.OpenAsync(call, stored.Id, Token)));
    }

    [Fact]
    public async Task Pieces_that_are_lost_before_the_end_of_the_upload_refuse_it()
    {
        await using var files = Create();
        var body = new GeneratedBody(4L * PostgresFileStore.PieceSize)
        {
            Before = async (position, _) =>
            {
                if (position != 3 * PostgresFileStore.PieceSize) return;
                var slot = await Database.ScalarAsync<short>("SELECT slot FROM portaqor.temporary_file");
                await Database.ExecuteAsync($"TRUNCATE {PostgresFileStore.Table(slot)}");
            },
        };

        var refusal = await Assert.ThrowsAsync<PortaqorException>(
            () => files.Incoming.StoreAsync(files.Call(Contact), TestFiles.Rule(3, ".pdf"), "a.pdf", null, body, Token));

        Assert.Equal(ErrorCode.Unavailable, refusal.Code);
        await AssertNothingIsLeftAsync(files);
    }
}
