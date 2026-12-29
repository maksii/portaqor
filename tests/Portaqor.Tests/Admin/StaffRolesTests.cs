using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Admin;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.Tether;
using Portaqor.Threshold;

namespace Portaqor.Tests.Admin;

public sealed class StaffRolesTests
{
    private static readonly Guid Person = new("5aff0000-0000-4000-8000-000000000001");

    private readonly FakeTimeProvider _time = new();
    private readonly SilentDataverse _dataverse = new();
    private readonly StaffRoles _roles;

    public StaffRolesTests()
    {
        var model = TestModel.Create(portaqor => portaqor.AddAdmin(), changes:
        [
            ("Portaqor:Admin:PublicUrl", "https://backend.example.com"), ("Portaqor:Admin:TenantId", "7e0a0000-0000-4000-8000-000000000001"), ("Portaqor:Admin:ClientId", "staff"),
            ("Portaqor:Admin:ClientSecret", "secret"),
        ]).Require();
        _roles = new StaffRoles(_dataverse, model.Sites, model.Settings, _time, NullLogger<StaffRoles>.Instance);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task While_dataverse_is_silent_one_person_waits_ten_seconds_and_the_next_ones_not_at_all()
    {
        var first = _roles.FindAsync(Person, Token);
        _time.Advance(TimeSpan.FromSeconds(9.9));
        Assert.False(first.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(0.2));
        await UnavailableAsync(first);

        _time.Advance(TimeSpan.FromSeconds(14.9));
        await UnavailableAsync(_roles.FindAsync(Person, Token));
        Assert.Equal(1, _dataverse.Asked);

        _time.Advance(TimeSpan.FromSeconds(0.2));
        var later = _roles.FindAsync(Person, Token);
        Assert.Equal(2, _dataverse.Asked);
        _time.Advance(TimeSpan.FromSeconds(10.1));
        await UnavailableAsync(later);
    }

    [Fact]
    public async Task A_person_who_leaves_says_nothing_about_dataverse()
    {
        using var left = new CancellationTokenSource();
        var first = _roles.FindAsync(Person, left.Token);
        await left.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        _ = _roles.FindAsync(Person, Token);
        Assert.Equal(2, _dataverse.Asked);
    }

    private static async Task UnavailableAsync(Task<StaffRole?> question) =>
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => question.WaitAsync(TimeSpan.FromSeconds(10), Token))).Code);

    /// <summary>Takes every question and never answers.</summary>
    private sealed class SilentDataverse : IApplicationConnection
    {
        public int Asked { get; private set; }

        public Task<IReadOnlyList<Row>> QueryAsync(EnvironmentRuntime environment, FetchQuery query, DataversePurpose purpose, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async Task<bool> HasEnabledUserAsync(EnvironmentRuntime environment, Guid objectId, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return false;
        }

        public Task<IReadOnlyList<RolePrivilege>> ReadRolePrivilegesAsync(EnvironmentRuntime environment, Guid roleId, DataversePurpose purpose, CancellationToken cancellationToken) => throw new NotSupportedException();

        public async Task<IReadOnlyList<Guid>> FindRootRolesAsync(EnvironmentRuntime environment, Guid objectId, CancellationToken cancellationToken)
        {
            Asked++;
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return [];
        }

        public Task<Guid> ReadOrganizationAsync(EnvironmentRuntime environment, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<IReadOnlyList<Row>>> QueryManyAsync(
            EnvironmentRuntime environment, IReadOnlyList<FetchQuery> queries, DataversePurpose purpose, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Row>?> FindRowsAsync(
            EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>?> FindIdsAsync(
            EnvironmentRuntime environment, string table, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>?> FindWithDescendantsAsync(
            EnvironmentRuntime environment, string table, IReadOnlyCollection<Guid> roots, int most, DataversePurpose purpose, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ChangePage> ReadChangesAsync(
            EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, string? marker, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ApplicationIdentity> WhoAmIAsync(EnvironmentRuntime environment, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
