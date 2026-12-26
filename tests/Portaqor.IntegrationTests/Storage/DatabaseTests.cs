using Npgsql;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Storage;

public sealed class DatabaseTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void The_pools_have_the_settings_that_the_statements_need()
    {
        using var test = new TestDatabase("Host=db.example.com;Username=portaqor;Include Error Detail=true");

        var prepared = new NpgsqlConnectionStringBuilder(test.Database.Source.ConnectionString);
        var unprepared = new NpgsqlConnectionStringBuilder(test.Database.Unprepared.ConnectionString);

        Assert.Equal((100, 32768, true, false), (prepared.MaxAutoPrepare, prepared.WriteBufferSize, prepared.NoResetOnClose, prepared.IncludeErrorDetail));
        Assert.Equal((0, 32768, true, false), (unprepared.MaxAutoPrepare, unprepared.WriteBufferSize, unprepared.NoResetOnClose, unprepared.IncludeErrorDetail));
        Assert.InRange(unprepared.MaxPoolSize, 1, 20);
    }

    [Fact]
    public void An_operator_can_replace_the_settings()
    {
        using var test = new TestDatabase("Host=db.example.com;MaxAutoPrepare=0;Timeout=2;Application Name=customer");

        var prepared = new NpgsqlConnectionStringBuilder(test.Database.Source.ConnectionString);

        Assert.Equal((0, 2, "customer"), (prepared.MaxAutoPrepare, prepared.Timeout, prepared.ApplicationName));
    }

    [Theory]
    [InlineData("Host=db.example.com;Passwort=very-secret")]
    [InlineData("Username=x;Password=very-secret")]
    public void A_wrong_connection_string_is_named_without_its_content(string text)
    {
        using var test = new TestDatabase(text);

        var exception = Assert.Throws<InvalidOperationException>(() => test.Database.Source);

        Assert.StartsWith("ConnectionStrings:Portaqor is not a ", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_replaced_password_works_without_a_restart()
    {
        var admin = new NpgsqlConnectionStringBuilder(await postgres.CreateDatabaseAsync());
        var role = $"rotated_{Guid.NewGuid():N}";
        await using var server = NpgsqlDataSource.Create(admin.ConnectionString);
        await RunAsync($"CREATE ROLE {role} LOGIN PASSWORD 'first-password'");
        using var test = new TestDatabase(For("first-password"));
        await using var held = await test.Database.OpenAsync(Token);
        await using (await test.Database.OpenAsync(Token)) { }

        await RunAsync($"ALTER ROLE {role} PASSWORD 'second-password'");
        test.Change("ConnectionStrings:Portaqor", "Host=;nonsense");
        // A text that cannot be used changes nothing. The old connections go on.
        await using (await test.Database.OpenAsync(Token)) { }
        test.Change("ConnectionStrings:Portaqor", For("second-password"));

        await using var other = await test.Database.OpenAsync(Token);
        Assert.NotEqual(held.ProcessID, other.ProcessID);
        await using var still = new NpgsqlCommand("SELECT current_user", held);
        Assert.Equal(role, await still.ExecuteScalarAsync(Token));

        string For(string password) => new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Username = role, Password = password }.ConnectionString;

        async Task RunAsync(string sql)
        {
            await using var command = server.CreateCommand(sql);
            await command.ExecuteNonQueryAsync(Token);
        }
    }

    [Fact]
    public async Task An_outage_is_unavailable_and_ends_with_the_next_connection()
    {
        var direct = new NpgsqlConnectionStringBuilder(await postgres.CreateDatabaseAsync());
        await using var proxy = new CutConnection(direct.Port);
        using var test = new TestDatabase(new NpgsqlConnectionStringBuilder(direct.ConnectionString) { Port = proxy.Port, Timeout = 5 }.ConnectionString);
        Assert.True(test.Database.IsAvailable);

        proxy.IsDown = true;
        var exception = await Assert.ThrowsAsync<PortaqorException>(async () => await test.Database.OpenAsync(Token));
        Assert.Equal(ErrorCode.Unavailable, exception.Code);
        Assert.False(test.Database.IsAvailable);

        proxy.IsDown = false;
        await using var connection = await test.Database.OpenAsync(Token);
        Assert.True(test.Database.IsAvailable);
    }

    [Fact]
    public async Task A_wrong_password_is_unavailable_and_not_in_the_message()
    {
        var admin = new NpgsqlConnectionStringBuilder(await postgres.CreateDatabaseAsync()) { Password = "wrong-password" };
        using var test = new TestDatabase(admin.ConnectionString);

        var exception = await Assert.ThrowsAsync<PortaqorException>(async () => await test.Database.OpenAsync(Token));

        Assert.Equal(ErrorCode.Unavailable, exception.Code);
        Assert.Contains(PostgresErrorCodes.InvalidPassword, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong-password", exception.ToString(), StringComparison.Ordinal);
    }
}
