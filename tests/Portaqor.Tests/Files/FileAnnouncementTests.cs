namespace Portaqor.Tests.Files;

public sealed class FileAnnouncementTests
{
    [Theory]
    [InlineData("missing", "not registered")]
    [InlineData("unrelated", "smp_case")]
    [InlineData("unbound", "smp_case")]
    [InlineData("elsewhere", "customers")]
    public void Changes_need_a_scope_on_the_same_record_and_site(string scope, string reason)
    {
        var problem = TestModel.OneProblem(p =>
        {
            Files(p).AnnounceChanges(scope).OnSites("customers");
            p.Scope("unrelated").OnRecord("smp_order").Allow(Rule.Baseline());
            p.Scope("unbound").WithoutRecord("Lobby").Allow(Rule.SignedIn());
            p.Scope("elsewhere").OnRecord("smp_case").Allow(Rule.Baseline()).OnSites("partners");
        }, TestModel.Named());

        Assert.Contains("files case.files", problem, StringComparison.Ordinal);
        Assert.Contains(reason, problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_shared_scope_can_be_registered_after_the_files()
    {
        TestModel.Valid(p =>
        {
            Files(p).AnnounceChanges("case").OnSites("customers", "partners");
            p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline()).OnSites("partners").SharedWith("customers");
        }, TestModel.Named());
    }

    [Fact]
    public void A_file_change_is_announced_only_once()
    {
        var problem = TestModel.OneProblem(p =>
        {
            p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());
            Files(p).AnnounceChanges("case").AnnounceChanges("case");
        });
        Assert.Contains("AnnounceChanges is called twice", problem, StringComparison.Ordinal);
    }

    private static FilesBuilder Files(PortaqorBuilder p) =>
        p.Files("case.files", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.Delete);
}
