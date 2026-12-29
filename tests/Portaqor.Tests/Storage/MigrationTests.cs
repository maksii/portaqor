using System.Text.RegularExpressions;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.Tests.Storage;

/// <summary>The files that <c>upgrade</c> runs. An older version of the service must go on while they do.</summary>
public sealed partial class MigrationTests
{
    [Fact]
    public void The_build_embeds_every_migration_under_its_stable_name()
    {
        var files = Directory.EnumerateFiles(Repository.PathOf("src", "Portaqor", "Storage", "Migrations"), "*.sql")
            .Select(path => "Portaqor.Storage.Migrations." + Path.GetFileName(path));
        var resources = typeof(Migration).Assembly.GetManifestResourceNames().Where(name => name.EndsWith(".sql", StringComparison.Ordinal));
        Assert.Equal(files.Order(StringComparer.Ordinal), resources.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Reading_no_resources_names_the_missing_files()
    {
        var read = Assert.Throws<InvalidOperationException>(() => Migration.Read([]));
        Assert.Contains("Portaqor.Storage.Migrations.", read.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_migrations_are_reported_before_opening_a_database()
    {
        var migrator = new Migrator(null!, TimeProvider.System);
        var run = await Assert.ThrowsAsync<InvalidOperationException>(() => migrator.RunAsync([], null, _ => { }, TestContext.Current.CancellationToken));
        Assert.Contains("Portaqor.Storage.Migrations.", run.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_file_only_adds()
    {
        Assert.NotEmpty(Migration.All);
        Assert.Equal(Enumerable.Range(1, Migration.All.Count), Migration.All.Select(migration => migration.Version));
        Assert.All(Migration.All, migration => Assert.Empty(Problems(migration)));
    }

    /// <summary>
    /// <c>upgrade</c> refuses a database whose files are not the ones that it has, so a file that a version has applied stays as it is, and a change
    /// is a new file. Add the files of each release, including candidates.
    /// </summary>
    [Fact]
    public void A_file_of_a_released_version_never_changes()
    {
        (string Name, string Checksum)[] released =
        [
            // v1.0.0
            ("0001_initial.sql", "C74831ADE1A70C7A1E8953D5A65C44FD146B0D9380432FEC62934BEEC543FE5A"),
            ("0002_job_input_id.sql", "03B67AED95FF9EB042E333D26D0E5EE7D4B14319C800C6543A054D54B512D3F2"),
            ("0003_job_input_id_index.sql", "AD57D21EAB062F885A7BAFE735C0DDE3B853C2304D20C14E16328B4DC0BDF27A"),
            // v1.1.0-rc.2
            ("0004_audit_job_index.sql", "85D9DFFE1260979932310D56E7ECFE406BC685CF7B3711A38D5078FAAF570129"),
            ("0005_job_resubmission.sql", "05D0F897C1F2547C011E39DBE491B69CF05C66D6094A3A0D4A02F16BBA9D2CAF"),
            // v1.1.0
            ("0006_live_presence.sql", "360DC1741C8945C0F625A26B20FE08E8AF79152996C80481FF78E7F5ADE554C6"),
            ("0007_live_presence_index.sql", "076D89F9EB6118423FF0D95010CDC18FBE492D806B842A7B8E8E76E83769FBC2"),
            ("0008_notifications.sql", "36EF925039C6C3AA4B95B468E9B15F8E129EC900788EF6ED3088946A8D87CD31"),
            ("0009_notification_expiry.sql", "460558476511CA4C6917ABFAAC998DE8A3EA293947282AC3D947F5B5137F2B7A"),
            ("0010_notification_lookup.sql", "F27CC83087CB23389EAE1505A7BB46A38730F7B0AFEBF4B3A031176A7175CE4D"),
            ("0011_notification_receipt_contact.sql", "CB0D6A2AB943FA3AEB47ED961009249E351E7DD2444E7E128D6F5F495F36232E"),
            ("0012_notifications_by_audience.sql", "B8D14FE5D20624D0576670573B62ECD8BA6800C78EAEE6B223D91AFDF0C0A9D1"),
            // v1.1.2
            ("0013_staff_page.sql", "CCF4976877F940BCBBD41F3E7AA3D82E55DE73FF41A779371482E51EECF3B7F6"),
            ("0014_job_site.sql", "D8AF8AEF39DD4FBD2F00AC6CBEB7720DF759CF39F7FB7ECC4AE97E8F9E943B18"),
            ("0015_audit_entry_site.sql", "652C9F284EB188DFE27E9A4BE2D147D07D17D03DAB8539AC9D42FBCA029CD168"),
            ("0016_request_problem_site.sql", "A8A710B53EBDEB4F4E98B29606B12BFDE6ED368E73119A9D0B2AA58C4CB53FD3"),
            ("0017_job_record.sql", "E62334D4CA4EB1A5BBDAB1D3665A57003F2AC24E0E3EFD125F25929DD0CC93C0"),
            ("0018_audit_entry_record.sql", "0C2443523BC9092ABCD16817692C3085E141579CCF117C5844210F8301224374"),
            ("0019_request_problem_record.sql", "2150CD639AC8A07975A2BE198FC6D9CC14B3ACDB02CDEF53B8080D7EE6E160C5"),
            ("0020_job_created.sql", "A3D826BAB4D31079FA7B57A3D2FFF4CF98918FB0EAFE12948552745E3755EACE"),
            ("0021_audit_entry_staff.sql", "A969FA4DBF071715BF5121C62ECD4E9D39A5A9AF480D00E6D674C6C3DF9C4706"),
            ("0022_webhook_delivery_site.sql", "00123A669C34BA04FBC15911DB6ABDCD04BBD094BAE50C509BE6114D3F8450FA"),
            ("0023_job_single.sql", "FCE0F857F23E473F3961002F84AF350645AE5125E7EFD2C5E05EC1313B3D76C3"),
            ("0024_job_single_index.sql", "CD44D42793AC65F3E4B1672790DB5CC3D8E6EDE14BC2CEA62A4E761EC8699931"),
            ("0025_job_wait_continue.sql", "3A6D985EAEC447B033622C5F62ADD913C125877D020440702CFEF3A49A4C6A3D"),
            ("0026_created_row.sql", "8208CE0CC4284A84F7EF42A242C1CA2A5B2BCC6F4A4BBF5E645A8BE7BBF57847"),
            ("0027_created_row_job_index.sql", "FC0F1B81B57D579FDFFBF3B195D4C0E1C04B5915BAC4CBBB9C3A4BB5E808DA73"),
            ("0028_job_mixed_hosts.sql", "B3614E34665D9BEB747F9A7A041ED3EE7AFF867B842741955A798A698B12BB37"),
            ("0029_job_wait_continue_index.sql", "821F564C70955B5527D8BBF2F4FD21BE731FC38B105664B03E95CAC10CCB5514"),
            ("0030_job_unchecked_index.sql", "18B9B31FBF427BA49BD13A67F7F2E7CFF004E41B3362441B5BE5F4F950E6901A"),
            ("0031_job_discard_index.sql", "952C4555B5ACE87EC4DB8F5917B3DB56945579500E125F70B855D5F253FA3F88"),
            ("0032_job_end.sql", "BD1BE0F1B73FDD5DDD3893949E9CC42756AE877356F31CEF593806B884A463D1"),
            ("0033_job_ends_index.sql", "2C971CDF71CD74F17EBB8C4281024343526C092D097E317F93A70B7DE7ACC41D"),
            ("0034_exclusive_lock.sql", "3EC249951E30CA8504AEDA23B84103F658CCE4CCDC6379F3106770BC6BC242BB"),
            ("0035_job_lock_unchecked.sql", "80CDB260176E7F962B35866C2D9DC457FB3818722887666EE747723BB31224C4"),
            ("0036_job_cancel_closed.sql", "B55F968BB2FB56D7D861CF0C28FB7163CAAEEF62BC4F26A56556454D6F34CA51"),
            ("0037_live_presence_detail.sql", "FC04B6AC9B0BFF19F21706F5EB512EE2CC1E328F62E4A8AE08D613F82D487433"),
            ("0038_live_presence_detail_index.sql", "E8DAED285B88D723ECE431BA7805478B483450C5A92224762F761F954659A321"),
            ("0039_job_shown.sql", "495C36CE62455331B38CB55B52E1A18558C4DCC40655269F25ACFB602A89856A"),
            ("0040_job_shown_index.sql", "212C37801C7FFCB6609090041BA45F0FBCAA77EEAEE60B042635AF1276F926C0"),
            ("0041_state_address.sql", "561CF75490D026301E77E231662A9F92F441D0D74804C0E2C75AFB4F42BE00B7"),
            ("0042_private_state.sql", "6F0DECF741510F58D5862E1F154C31C74B48C1B8D01624539F74B8D2DF244056"),
            ("0043_message_withdrawal.sql", "8FDCE2F5B306143F303A06D8CDF08809B690053185A97C10E8E50D263D34F897"),
            ("0044_conversation.sql", "52166AA25968B949CA547D3719F694916BE3028D4F44D33F284AD5AC4303DCE3"),
            ("0045_host_retention.sql", "6C035774FF28AF8893310CB82996FCDEB6F2BC5D9D54BFA78FCC1A1DA0571E88"),
            ("0046_event_message_id.sql", "A387AD9138386870BCF47F9DFF3E341AFAF245FC0EBE94A15C922B1481C7644D"),
            ("0047_event_expires_at.sql", "8F55C08559D93457AABC8E78250A20123580797D53D238AC8394214A58135D9C"),
            ("0048_notification_message_id.sql", "E14965DD594F520303D7B572BCEDE7DDCECE8CFC904E9F25C3C8A6B27AF98370"),
            ("0049_notification_expires_at.sql", "DB6EFB1C4214AAED9758340B4FAFEB208D6910FDA37CE59B846BD2A6B77578F2"),
            ("0050_conversation_revision.sql", "235A2351694135CE471249D1B5B4625BCBEB459D5B759E1E31E11B04B9E2AEB3"),
            ("0051_live_presence_visit.sql", "081AC9F29F0EEADD3088F751245EDE78F6849D47038E2DB172FD1DE79A34A06F"),
            ("0052_request_problem_operation.sql", "6E91D36B7E294F02C93B52AD020DCDA5F85DCC36C97B11E687CE46A1F16023A8"),
            ("0053_incoming_event_reference.sql", "F6E5CD3C35EA6F3EA5D49D8E87176B8DF98E374BA10DC915CDE33BD3C089E19B"),
            ("0054_request_result.sql", "DD0696FD31304ABB4A360B23EF37FBA1692DE7AF4B15CE054E719A5DA37CB30A"),
            ("0055_request_result_index.sql", "CE80C2E9BF405E0F6227F49DA9939D012DC79131267DFBBDD726A18E0681B187"),
            ("0056_conversation_audience.sql", "DBAFA6A1188C90786BCA0C1CA41790FE52C42495F4BBF0A4B91902410D700F84"),
            ("0057_exclusive_cleanup.sql", "C455F9148178671A19F94763FBBB3E8615D4D38AA795E7BE2EAEEB877CA92847"),
            ("0058_conversation_entry.sql", "F65694603E4590CC7408695D218C943D6FA438BCAEEF61D3B9B0E9F9E2DE7B9A"),
            ("0059_conversation_control.sql", "CAA115BBFE14623E684775B9DA9406C72346F5193C90DD94839F25AE89B74491"),
            ("0060_conversation_previous.sql", "7E9686BFED17B6376B4F9CFA2E81B8E9D1DED3170E4A63D594AAF51769C6CC7E"),
            ("0061_conversation_forget.sql", "A9CA03FAB65B8E80CF3CE54B2013CA152D078C2219456A508B7B76862D48741C"),
            ("0062_conversation_observe.sql", "D6168FF9E94AE37DC5B6FD9D9A5E88C7DECD90B2747E5894E9EB9DC8AF7E6F41"),
            ("0063_conversation_order.sql", "843D6B540BE206BD33B1961A30EB84881F4D9AC90E34D51503485474E2985728"),
            ("0064_conversation_deadline.sql", "70EB6BAD354E81510882DC6E89D3A88CBBE84A46FDB17818C62D972DA3EF863E"),
            ("0065_conversation_available.sql", "0B7A5E0007C78C5BE65E18D408BFBFC76372FCF530F67426F3DA9E461FBB64A2"),
        ];

        Assert.Equal(released, Migration.All.Take(released.Length).Select(migration => (migration.Name, Convert.ToHexString(migration.Checksum))));
    }

    [Theory]
    [InlineData("ALTER TABLE portaqor.job DROP COLUMN input;")]
    [InlineData("alter table portaqor.job\n    rename column input to content;")]
    [InlineData("ALTER TABLE portaqor.job ALTER COLUMN attempt TYPE bigint;")]
    [InlineData("ALTER TABLE portaqor.job ALTER attempt SET DATA TYPE bigint;")]
    [InlineData("ALTER TABLE portaqor.job ALTER COLUMN input SET NOT NULL;")]
    [InlineData("DROP TABLE portaqor.job;")]
    [InlineData("TRUNCATE portaqor.job;")]
    [InlineData("CREATE INDEX job_x ON portaqor.job (site);", "1_x.sql", "2_x.sql")]
    [InlineData("-- portaqor: no transaction\nCREATE INDEX CONCURRENTLY job_x ON portaqor.job (site);")]
    [InlineData("-- portaqor: no transaction\nCREATE INDEX CONCURRENTLY IF NOT EXISTS job_x ON portaqor.job (site);\nSELECT 1;")]
    public void The_check_finds_what_would_break_the_running_service(string text, params string[] names)
    {
        var migration = Migration.Read((names.Length == 0 ? ["1_x.sql"] : names).Select(name => (name, text)))[^1];

        Assert.NotEmpty(Problems(migration));
    }

    [Fact]
    public void The_lines_at_the_top_say_how_to_run_a_file()
    {
        var migrations = Migration.Read(
        [
            ("0003_c.sql", "-- Note.\n-- portaqor: compatible from 2\n-- portaqor: no transaction\nCREATE INDEX CONCURRENTLY IF NOT EXISTS x ON t (a);"),
            ("0001_a.sql", "CREATE TABLE t (a int);"),
            ("0002_b.sql", "SELECT 1;\n-- portaqor: compatible from 2\n-- portaqor: no transaction\n"),
            ("0004_d.sql", "SELECT 1;"),
        ]);

        Assert.Equal([(1, 1, true), (2, 1, true), (3, 2, false), (4, 2, true)], migrations.Select(migration => (migration.Version, migration.CompatibleFrom, migration.InTransaction)));
    }

    [Fact]
    public void The_checksum_is_the_same_wherever_the_file_was_checked_out()
    {
        byte[] Checksum(string text) => Migration.Read([("0001_a.sql", text)])[0].Checksum;

        Assert.Equal(Checksum("SELECT 1;\nSELECT 2;\n"), Checksum("SELECT 1;\r\nSELECT 2;\r\n"));
        Assert.NotEqual(Checksum("SELECT 1;\n"), Checksum("SELECT 2;\n"));
    }

    private static List<string> Problems(Migration migration)
    {
        var problems = new List<string>();
        var sql = Comments().Replace(migration.Text, "");
        // The first file creates everything, so nothing can be in its way.
        var forbidden = Forbidden().Match(sql);
        if (forbidden.Success) problems.Add($"{migration.Name}: {forbidden.Value}");
        if (migration.Version > 1 && migration.InTransaction && BlockingIndex().Match(sql) is { Success: true } index) problems.Add($"{migration.Name}: {index.Value} blocks writes.");
        if (migration.InTransaction) return problems;
        // It can run again after a failure, so it has one statement that may find its own result.
        if (sql.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Length != 1) problems.Add($"{migration.Name}: more than one statement.");
        if (!sql.Contains("IF NOT EXISTS", StringComparison.OrdinalIgnoreCase)) problems.Add($"{migration.Name}: IF NOT EXISTS is missing.");
        return problems;
    }

    [GeneratedRegex("--[^\n]*")]
    private static partial Regex Comments();

    [GeneratedRegex(@"\b(DROP|RENAME|TRUNCATE\s+(TABLE\s+)?portaqor|ALTER\s+(COLUMN\s+)?\w+\s+(SET\s+DATA\s+)?TYPE|SET\s+NOT\s+NULL)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Forbidden();

    [GeneratedRegex(@"\bCREATE\s+(UNIQUE\s+)?INDEX\s+(?!CONCURRENTLY)\S+", RegexOptions.IgnoreCase)]
    private static partial Regex BlockingIndex();
}
