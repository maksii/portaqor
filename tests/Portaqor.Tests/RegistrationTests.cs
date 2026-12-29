using System.Text;
using System.Text.Json.Nodes;
using Portaqor.Definitions;
using Portaqor.TestKit;

namespace Portaqor.Tests;

public sealed class RegistrationTests
{
    private static readonly PublicLimits Limits = new(16, 10, 5, 10);

    [Fact]
    public void Sharing_a_record_check_requires_a_named_row_with_no_columns_or_version()
    {
        static OperationBuilder<RecordContext, None, None> Operation(PortaqorBuilder p) =>
            p.Operation<None, None>("typing").OnRecord("smp_case", _ => Guid.NewGuid(), Privilege.Read | Privilege.Write).Allow(Rule.Baseline()).SharesRecordCheck();

        Assert.Contains("SharesRecordCheck", TestModel.OneProblem(p => Operation(p).Writes("smp_title").Handle(Nothing)), StringComparison.Ordinal);
        Assert.Contains("SharesRecordCheck", TestModel.OneProblem(p => Operation(p).Reads("smp_title").Handle(Nothing)), StringComparison.Ordinal);
        Assert.Contains("ExpectsVersion", TestModel.OneProblem(p => Operation(p).ExpectsVersion(_ => "1").Handle(Nothing)), StringComparison.Ordinal);
        Assert.Contains("OnRecord", TestModel.OneProblem(p => p.Operation<None, None>("typing").WithoutRecord("room").Allow(Rule.SignedIn()).SharesRecordCheck().Handle(Nothing)), StringComparison.Ordinal);
    }

    [Fact]
    public void A_service_can_limit_the_sign_in_types_offered_by_configuration()
    {
        const string Path = "Portaqor:Services:erp:";
        static void Register(PortaqorBuilder p) => p.Service("erp", ServiceSignIn.FromSettings(ConfiguredSignIn.ManagedIdentity, ConfiguredSignIn.ClientCredentials),
            new ServiceLimits { MaxRetries = 0, RefreshOnUnauthorized = false, TokenReuse = TimeSpan.Zero, TokenTimeout = TimeSpan.FromSeconds(3), LogCalls = false });
        var problem = TestModel.OneProblem(Register, null, (Path + "Url", "https://example.com/"), (Path + "SignIn", "None"));
        Assert.Contains("not allowed", problem, StringComparison.Ordinal);

        var valid = TestModel.Valid(Register, null, (Path + "Url", "https://example.com/"), (Path + "SignIn", "ManagedIdentity"), (Path + "Scope", "api://orders/.default"));
        Assert.Equal(0, valid.Services["erp"].Settings.MaxRetries);
        Assert.False(valid.Services["erp"].Settings.RefreshOnUnauthorized);
        Assert.False(valid.Services["erp"].Settings.LogCalls);
        Assert.Equal(TimeSpan.Zero, valid.Services["erp"].Settings.TokenReuse);
        Assert.Equal(TimeSpan.FromSeconds(3), valid.Services["erp"].Settings.TokenTimeout);
        var overridden = TestModel.Valid(Register, null, (Path + "Url", "https://example.com/"), (Path + "SignIn", "ManagedIdentity"),
            (Path + "Scope", "api://orders/.default"), (Path + "MaxRetries", "1"), (Path + "RefreshOnUnauthorized", "true"),
            (Path + "LogCalls", "true"), (Path + "TokenReuse", "00:02:00"), (Path + "TokenTimeout", "00:00:30")).Services["erp"].Settings;
        Assert.Equal(1, overridden.MaxRetries);
        Assert.True(overridden.RefreshOnUnauthorized);
        Assert.True(overridden.LogCalls);
        Assert.Equal(TimeSpan.FromMinutes(2), overridden.TokenReuse);
        Assert.Equal(TimeSpan.FromSeconds(30), overridden.TokenTimeout);
        Assert.Contains("MaxRetries", TestModel.OneProblem(p => p.Service("erp", ServiceSignIn.None(), new ServiceLimits { MaxRetries = -1 }), null,
            (Path + "Url", "https://example.com/")), StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_policy_needs_a_file_and_valid_timeouts()
    {
        Assert.Contains("AcceptsFile", TestModel.OneProblem(p => p.Operation<None, None>("order").WithoutRecord("test").Allow(Rule.SignedIn())
            .InspectFiles(new FileInspection { RequireScanner = true }).Handle(Nothing)), StringComparison.Ordinal);
        Assert.Contains("ScanTimeout", TestModel.OneProblem(p => p.Job<None, None>("order").WithoutRecord("test").Allow(Rule.SignedIn())
            .AcceptsFile(1, ".txt").InspectFiles(new FileInspection { ScanTimeout = TimeSpan.Zero }).Handle((_, _, _) => Task.FromResult(None.Value))), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_complete_operation_becomes_a_definition()
    {
        var operation = TestModel.Valid(p => p.Operation<CaseInput, CaseResult>("case.update")
            .OnRecord("smp_case", input => input.CaseId, Privilege.Write)
            .Allow(Rule.Baseline())
            .Reads("smp_title")
            .ReadsFrom("account", "name")
            .Writes("smp_title")
            .Lookup("smp_accountid", "account", input => input.AccountId)
            .ExpectsVersion(input => input.Version)
            .MaxDecisionAge(TimeSpan.Zero)
            .Limits(bodyKb: 8, perMinute: 5)
            .Handle((_, input, _) => Task.FromResult(new CaseResult(input.CaseId)))).Operations["case.update"];

        var input = new CaseInput(Guid.CreateVersion7(), Guid.CreateVersion7(), "v1");
        Assert.Equal(TargetKind.Record, operation.Data.Target);
        Assert.Equal(Privilege.Read | Privilege.Write | Privilege.AppendTo, operation.Data.Required);
        Assert.Equal(input.CaseId, operation.RecordId!(input));
        Assert.Equal(input.AccountId, operation.Data.Lookups.Single().Id!(input));
        Assert.Equal("v1", operation.ExpectsVersion!(input));
        Assert.Same(operation.Data.Rule, operation.Data.Lookups.Single().Rule);
        Assert.Equal((8 * 1024, 5, TimeSpan.Zero), (operation.BodyLimit, operation.PerMinute, operation.MaxDecisionAge));
        Assert.Equal(new CaseResult(input.CaseId), await operation.Handler(new TestContextOf(), input, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void A_record_age_can_only_shorten_the_host_and_decision_age_and_also_applies_to_job_rules()
    {
        var age = TimeSpan.FromSeconds(7);
        var job = TestModel.Valid(p =>
        {
            p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline()).MaxRecordAge(TimeSpan.FromSeconds(3));
            p.Job<CaseInput, None>("job").OnRecord("smp_case", input => input.CaseId, Privilege.Read)
                .MaxRecordAge(TimeSpan.FromMinutes(1)).Allow(Rule.Baseline()).AllowStart(Rule.SignedIn())
                .Input<Approval>("approval", Rule.Baseline()).ShownOn("case", Rule.Baseline())
                .Handle((_, _, _) => Task.FromResult(None.Value));
        }, changes: [("Portaqor:Decisions:MaxRecordAge", "00:00:07")]).Jobs["job"];
        foreach (var data in new[] { job.Start, job.Data, job.Watch, job.Cancel, job.Inputs["approval"].Rules })
        {
            Assert.Equal(age, data.MaxRecordAge);
            Assert.Equal(TimeSpan.Zero, data.RecordAge(TimeSpan.Zero));
        }
        Assert.Equal(TimeSpan.FromSeconds(3), Assert.Single(job.ShownOn).Data.MaxRecordAge);

        Assert.Contains("MaxRecordAge", TestModel.OneProblem(p => p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline())
            .MaxRecordAge(TimeSpan.FromHours(2))), StringComparison.Ordinal);
        Assert.Contains("MaxRecordAge", TestModel.OneProblem(p => p.Operation<CaseInput, None>("read")
            .OnRecord("smp_case", input => input.CaseId, Privilege.Read).ReadOnly().Allow(Rule.Baseline())
            .MaxRecordAge(TimeSpan.FromSeconds(-1)).Handle((_, _, _) => Task.FromResult(None.Value))), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Portaqor:Disabled:0:Name", "order.export")]
    [InlineData("Portaqor:Disabled:0", " ")]
    public void A_malformed_disabled_entry_must_not_silently_leave_a_call_enabled(string path, string value)
    {
        var problem = TestModel.OneProblem(p => p.Operation<None, None>("order.export").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(Nothing), null, (path, value));
        Assert.Contains("Portaqor:Disabled:0", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_registration_that_is_switched_off_is_judged_and_then_left_out()
    {
        (string, string?)[] off = [("Portaqor:Disabled:0", "order.export"), ("Portaqor:Disabled:1", "files.delete"), ("Portaqor:Disabled:2", "both"), ("Portaqor:Services:erp:Url", "https://erp.example.com")];
        var registrations = TestModel.Valid(Register, null, off);

        Assert.Equal(["files.list", "order.read"], registrations.Operations.Keys.Order());
        Assert.Equal(["order.close"], registrations.Jobs.Keys);
        Assert.Equal(["both", "order.export"], registrations.DisabledJobs.Keys.Order());
        Assert.Equal(["closing"], registrations.Schedules.Keys);
        Assert.Equal(["erp"], registrations.Services.Keys);
        Assert.Equal(["job both", "job order.export", "operation both", "operation files.delete", "schedule nightly"], registrations.Disabled.Order());
        Assert.DoesNotContain(registrations.Calls, call => registrations.Disabled.Contains(call.Label));

        // One text instead of a list, and a whole files registration.
        Assert.Equal(["both", "order.read"], TestModel.Valid(Register, null, ("Portaqor:Disabled", "files"), off[^1]).Operations.Keys.Order());
        Assert.Empty(TestModel.Valid(Register, null, off[^1]).Disabled);
        var onlyJob = TestModel.Valid(Register, null, ("Portaqor:Disabled", "job both"), off[^1]);
        Assert.Contains("both", onlyJob.Operations.Keys);
        Assert.Contains("both", onlyJob.DisabledJobs.Keys);
        var onlyOperation = TestModel.Valid(Register, null, ("Portaqor:Disabled", "operation both"), off[^1]);
        Assert.DoesNotContain("both", onlyOperation.Operations.Keys);
        Assert.Contains("both", onlyOperation.Jobs.Keys);
        Assert.Equal(["both", "order.read"], TestModel.Valid(Register, null, ("Portaqor:Disabled", "files files"), off[^1]).Operations.Keys.Order());
        // Its own mistakes are still found, so that nobody meets them when they switch it on.
        Assert.StartsWith("operation bad: Allow is required", TestModel.OneProblem(p => p.Operation<None, None>("bad").WithoutRecord("reason").Handle(Nothing), null, ("Portaqor:Disabled:0", "bad")), StringComparison.Ordinal);

        static void Register(PortaqorBuilder p)
        {
            p.Service("erp", ServiceSignIn.None());
            p.Operation<None, None>("order.read").WithoutRecord("reason").Allow(Rule.SignedIn()).Handle(Nothing);
            p.Operation<None, None>("both").WithoutRecord("reason").Allow(Rule.SignedIn()).Handle(Nothing);
            foreach (var job in new[] { "both", "order.export", "order.close" }) p.Job<None, None>(job).WithoutRecord("reason").Allow(Rule.Systems()).Handle(Nothing);
            p.Files("files", "smp_case").Can(FileActions.List | FileActions.Delete).Allow(Rule.Baseline()).Notes(Rule.Baseline());
            p.Schedule("nightly", "0 1 * * *", "Europe/Kyiv").OnSites("customers").Starts("order.export", None.Value);
            p.Schedule("closing", "0 1 * * *", "Europe/Kyiv").OnSites("customers").Starts("order.close", None.Value);
        }
    }

    [Theory]
    [InlineData("order.raed")]
    [InlineData("job order.read")]
    [InlineData("Order.Read")]
    [InlineData("erp")]
    [InlineData("nightly")]
    public void A_wrong_name_among_those_that_are_switched_off_stops_startup(string name) =>
        Assert.Equal($"Portaqor:Disabled names '{name}', which is not a registered operation, job or files registration.", TestModel.OneProblem(p =>
        {
            p.Service("erp", ServiceSignIn.None());
            p.Operation<None, None>("order.read").WithoutRecord("reason").Allow(Rule.SignedIn()).Handle(Nothing);
            p.Job<None, None>("order.close").WithoutRecord("reason").Allow(Rule.Systems()).Handle(Nothing);
            p.Schedule("nightly", "0 1 * * *", "Europe/Kyiv").OnSites("customers").Starts("order.close", None.Value);
        }, null, ("Portaqor:Disabled:0", name), ("Portaqor:Disabled:1", "order.read"), ("Portaqor:Services:erp:Url", "https://erp.example.com")));

    [Fact]
    public void An_unknown_right_stops_startup_even_next_to_a_known_right()
    {
        var problem = TestModel.OneProblem(p => p.Operation<CaseInput, None>("bad").OnRecord("smp_case", input => input.CaseId, Privilege.Read | (Privilege)64)
            .Allow(Rule.Baseline()).Handle(NothingFor));
        Assert.Contains("unknown privilege", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_kind_without_a_rule_stops_startup()
    {
        var problems = TestModel.Create(p =>
        {
            p.Operation<None, None>("op").WithoutRecord("reason").Handle(Nothing);
            p.Job<None, None>("job").WithoutRecord("reason").Handle(Nothing);
            p.Scope("scope").WithoutRecord("reason");
            p.Files("files", "smp_case").Can(FileActions.List);
        }).Problems;

        Assert.Equal(
            ["files files: Allow", "files files: Notes", "job job: Allow", "operation op: Allow", "scope scope: Allow"],
            problems.Where(problem => problem.Contains("is required", StringComparison.Ordinal)).Select(problem => problem.Split(" is required")[0]).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Work_without_a_record_needs_a_reason(string reason)
    {
        Assert.Equal("operation a: WithoutRecord needs a reason.", TestModel.OneProblem(p => p.Operation<None, None>("a").WithoutRecord(reason).Allow(Rule.SignedIn()).Handle(Nothing)));
        Assert.Equal("job a: WithoutRecord needs a reason.", TestModel.OneProblem(p => p.Job<None, None>("a").WithoutRecord(reason).Allow(Rule.SignedIn()).Handle(Nothing)));
        Assert.Equal("scope a: WithoutRecord needs a reason.", TestModel.OneProblem(p => p.Scope("a").WithoutRecord(reason).Allow(Rule.SignedIn())));
    }

    [Fact]
    public void Missing_steps_and_repeated_ones_are_named()
    {
        Assert.Equal("operation a: Handle is required.", TestModel.OneProblem(p => p.Operation<None, None>("a").WithoutRecord("r").Allow(Rule.SignedIn())));
        Assert.Equal("operation a: Allow is called twice.", TestModel.OneProblem(p => p.Operation<None, None>("a").WithoutRecord("r").Allow(Rule.SignedIn()).Allow(Rule.Systems()).Handle(Nothing)));
        Assert.Contains("say what it is about", TestModel.Create(p => p.Operation<None, None>("a")).Problems[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Names_are_checked_and_used_once()
    {
        Assert.StartsWith("operation Case/x: 'Case/x' is not a valid name.", TestModel.OneProblem(p => Simple(p, "Case/x")), StringComparison.Ordinal);
        Assert.Contains("operation a is registered 2 times.", TestModel.Create(p => { Simple(p, "a"); Simple(p, "a"); }).Problems);
        Assert.Contains("scope a is registered more than once.", TestModel.Create(p =>
        {
            p.Scope("a").WithoutRecord("r").Allow(Rule.SignedIn());
            p.Scope("a").WithoutRecord("r").Allow(Rule.SignedIn());
        }).Problems);
    }

    [Theory]
    [MemberData(nameof(RulesForSignedIn))]
    public void A_public_operation_takes_only_custom_and_system_rules(string name)
    {
        var rule = name switch { "baseline" => Rule.Baseline(), "roles" => Rule.Roles("A"), "signed-in" => Rule.SignedIn(), _ => Rule.Owner() };
        var problems = TestModel.Create(p => p.Operation<CaseInput, None>("a").OnRecord("smp_case", input => input.CaseId, Privilege.Read)
            .Allow(Rule.Any(Rule.Custom<Evaluator>(), rule)).Public(Limits, input => input.Version ?? "").Handle((_, _, _) => Task.FromResult(None.Value))).Problems;

        Assert.NotEmpty(problems);
        Assert.All(problems, problem => Assert.StartsWith("operation a: ", problem, StringComparison.Ordinal));
        if (name != "owner") Assert.Contains("Callers", Assert.Single(problems), StringComparison.Ordinal);
    }

    public static TheoryData<string> RulesForSignedIn() => ["baseline", "roles", "signed-in", "owner"];

    [Fact]
    public void Named_callers_can_share_a_public_job_that_still_needs_a_custom_rule_for_visitors()
    {
        static void Register(PortaqorBuilder p, Rule rule) => p.Job<None, None>("report").WithoutRecord("test").Allow(rule)
            .StartableByPages().Public(Limits, _ => "x").Handle(Nothing);

        var caller = Rule.Callers("warehouse");
        TestModel.Valid(p => Register(p, Rule.Any(caller, Rule.Custom<Evaluator>())));
        Assert.Contains("needs a Custom", TestModel.OneProblem(p => Register(p, caller)), StringComparison.Ordinal);
    }

    [Fact]
    public void A_list_job_can_use_a_named_caller_rule_without_a_single_record()
    {
        static void Register(PortaqorBuilder p, Rule watch) => p.Job<None, None>("report").OnList("smp_case").Allow(Rule.Systems())
            .Watch(watch).Handle((_, _, _) => Task.FromResult(None.Value));

        TestModel.Valid(p => Register(p, Rule.Callers("warehouse")));
        Assert.Contains("Callers", TestModel.OneProblem(p => Register(p, Rule.Baseline())), StringComparison.Ordinal);
    }

    [Fact]
    public void Owner_is_possible_only_for_an_existing_job()
    {
        Assert.StartsWith("job a: Owner is only", TestModel.OneProblem(p => p.Job<None, None>("a").WithoutRecord("r").Allow(Rule.Owner()).Handle(Nothing)), StringComparison.Ordinal);
        var job = TestModel.Valid(p => p.Job<None, None>("a").WithoutRecord("r").Allow(Rule.Custom<Evaluator>()).StartableByPages().Public(Limits, _ => "x")
            .Watch(Rule.Any(Rule.Owner(), Rule.Roles("Manager"))).Input<Approval>("approval", Rule.Owner()).Handle(Nothing)).Jobs["a"];

        Assert.Equal("any(owner, roles(Manager))", job.Watch.Rule.ToString());
        Assert.Equal("owner", job.Cancel.Rule.ToString());
        Assert.Equal("owner", job.Inputs["approval"].Rules.Rule.ToString());
    }

    [Fact]
    public void A_public_operation_needs_a_statement_about_the_proxy()
    {
        static void Register(PortaqorBuilder p) => p.Operation<None, None>("a").WithoutRecord("r").Allow(Rule.Custom<Evaluator>()).Public(Limits, _ => "x").Handle(Nothing);

        Assert.StartsWith("Portaqor:Proxy is required", TestModel.OneProblem(Register, null, ("Portaqor:Proxy:None", null)), StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(10), TestModel.Valid(Register).Operations["a"].TimeLimit);
    }

    [Fact]
    public void A_public_operation_without_one_of_its_parts_stops_startup()
    {
        static void Public(PortaqorBuilder p, PublicLimits limits, Rule? rule = null) =>
            p.Operation<None, None>("a").WithoutRecord("r").Allow(rule ?? Rule.Custom<Evaluator>()).Public(limits, _ => "x").Handle(Nothing);

        Assert.Empty(TestModel.Create(p => Public(p, Limits)).Problems);
        Assert.StartsWith("operation a: Allow is required.", TestModel.OneProblem(p => p.Operation<None, None>("a").WithoutRecord("r").Public(Limits, _ => "x").Handle(Nothing)), StringComparison.Ordinal);
        Assert.Contains(TestModel.Create(p => Public(p, Limits, Rule.SignedIn())).Problems, problem => problem.Contains("needs a Custom", StringComparison.Ordinal));
        foreach (var (limits, name) in new[]
        {
            (Limits with { BodyKb = 0 }, nameof(PublicLimits.BodyKb)), (Limits with { Seconds = 0 }, nameof(PublicLimits.Seconds)),
            (Limits with { PerAddressPerMinute = 0 }, nameof(PublicLimits.PerAddressPerMinute)), (Limits with { PerReferencePerHour = 0 }, nameof(PublicLimits.PerReferencePerHour)),
        })
        {
            Assert.Contains(name, TestModel.OneProblem(p => Public(p, limits)), StringComparison.Ordinal);
        }

        Assert.Throws<ArgumentNullException>(() => TestModel.Create(p => p.Operation<None, None>("a").WithoutRecord("r").Allow(Rule.Custom<Evaluator>()).Public(Limits, null!).Handle(Nothing)));
    }

    [Fact]
    public void Public_limits_must_all_be_set_and_stand_alone()
    {
        var problems = TestModel.Create(p => p.Operation<None, None>("a").WithoutRecord("r").Allow(Rule.Custom<Evaluator>()).Public(new PublicLimits(0, 0, -1, 0), _ => "x")
            .Limits(bodyKb: 1).TimeLimit(TimeSpan.FromSeconds(1)).Handle(Nothing)).Problems;

        Assert.Equal(6, problems.Count);
    }

    [Fact]
    public void Writes_need_a_privilege_that_writes()
    {
        Assert.Contains("Privilege.Write", TestModel.OneProblem(p => Case(p, Privilege.Read).Writes("smp_title").Handle(NothingFor)), StringComparison.Ordinal);
        Assert.Contains("Privilege.Write", TestModel.OneProblem(p => Case(p, Privilege.Delete).Lookup("smp_accountid", "account").Handle(NothingFor)), StringComparison.Ordinal);
        Assert.Contains("Privilege.Write", TestModel.OneProblem(p => Case(p, Privilege.Read).Links("smp_case_account", "account").Handle(NothingFor)), StringComparison.Ordinal);
        Assert.Contains("Privilege.Delete", TestModel.OneProblem(p => Case(p, Privilege.Write).DeletesChildRows().Handle(NothingFor)), StringComparison.Ordinal);
        Assert.Contains("ReadOnly", TestModel.OneProblem(p => Case(p, Privilege.Write).ReadOnly().Handle(NothingFor)), StringComparison.Ordinal);
        Assert.Contains("OnCreate", TestModel.OneProblem(p => Case(p, Privilege.Create).Handle(NothingFor)), StringComparison.Ordinal);
    }

    [Fact]
    public void A_further_privilege_is_asked_and_gives_the_handler_nothing()
    {
        var operation = TestModel.Valid(p => Case(p, Privilege.Read).ReadOnly().RequiresAlso(Privilege.Write).Handle(NothingFor)).Operations.Values.Single();
        Assert.Equal((true, Privilege.Read, Privilege.Write, Privilege.Read | Privilege.Write), (operation.ReadOnly, operation.Data.Named, operation.Data.Also, operation.Data.Required));

        Assert.Contains("RequiresAlso", TestModel.OneProblem(p => Case(p, Privilege.Write).ReadOnly().Handle(NothingFor)), StringComparison.Ordinal);
        Assert.Contains("RequiresAlso", TestModel.OneProblem(p => Case(p, Privilege.Read).RequiresAlso(Privilege.None).Handle(NothingFor)), StringComparison.Ordinal);
        Assert.Contains("RequiresAlso", TestModel.OneProblem(p => Case(p, Privilege.Read).RequiresAlso(Privilege.Create).Handle(NothingFor)), StringComparison.Ordinal);
        Assert.Contains("Privilege.Write", TestModel.OneProblem(p => Case(p, Privilege.Read).RequiresAlso(Privilege.Write).Writes("smp_title").Handle(NothingFor)), StringComparison.Ordinal);
        Assert.Contains("RequiresAlso", TestModel.OneProblem(p => p.Scope("s").WithoutRecord("r").Allow(Rule.SignedIn()).RequiresAlso(Privilege.Write)), StringComparison.Ordinal);
    }

    [Fact]
    public void A_further_privilege_counts_for_everything_about_a_job_and_for_files()
    {
        var job = TestModel.Valid(p => p.Job<CaseInput, None>("a").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline()).RequiresAlso(Privilege.Write)
            .Watch(Rule.Baseline()).Cancel(Rule.Baseline()).Input<None>("approval", Rule.Baseline()).Handle(NothingFor)).Jobs.Values.Single();
        Assert.All([job.Data, job.Watch, job.Cancel, job.Inputs.Values.Single().Rules], data => Assert.Equal(Privilege.Read | Privilege.Write, data.Required));

        var files = TestModel.Valid(p => Files(p).RequiresAlso(Privilege.Write)).Operations;
        Assert.Equal(Privilege.Read | Privilege.Write, files["files.list"].Data.Required);
        Assert.Equal(Privilege.Read | Privilege.Append | Privilege.Write, files["files.upload"].Data.Required);
        Assert.Contains("RequiresAlso", TestModel.OneProblem(p => Files(p).RequiresAlso(Privilege.Create)), StringComparison.Ordinal);

        static FilesBuilder Files(PortaqorBuilder p) => p.Files("files", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.All).Accepts(1, ".pdf");
    }

    /// <summary>These rules give the same answer for every privilege, so the further one would never be asked for.</summary>
    [Fact]
    public void A_further_privilege_needs_a_rule_that_asks_for_it()
    {
        foreach (var rule in new[] { Rule.SignedIn(), Rule.Roles("Editor"), Rule.Any(Rule.SignedIn(), Rule.Roles("Editor")), Rule.MayCreate("smp_task"), Rule.All(Rule.SignedIn(), Rule.MayCreate("smp_task", "smp_caseid")) })
        {
            Assert.Contains("RequiresAlso", TestModel.OneProblem(p => p.Operation<CaseInput, None>("a").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(rule).RequiresAlso(Privilege.Write).ReadOnly().Handle(NothingFor)), StringComparison.Ordinal);
            Assert.Contains("RequiresAlso", TestModel.OneProblem(p => p.Scope("s").OnRecord("smp_case").Allow(rule).RequiresAlso(Privilege.Write)), StringComparison.Ordinal);
        }

        Assert.DoesNotContain("Whoever passes", NoteOf(Rule.All(Rule.Baseline(), Rule.Roles("Editor"))), StringComparison.Ordinal);
        // Meant like this, but a reviewer has to see it.
        Assert.Contains("Whoever passes roles(Manager) needs no such right.", NoteOf(Rule.Any(Rule.Baseline(), Rule.Roles("Manager"))), StringComparison.Ordinal);

        static string NoteOf(Rule rule) => Hosting.RegistrationNotes.Of(TestModel.Create(p => p.Scope("s").OnRecord("smp_case").Allow(rule).RequiresAlso(Privilege.Write))).Single(note => note.Contains("also requires", StringComparison.Ordinal));
    }

    [Fact]
    public void A_stamped_column_is_no_lookup_and_no_parent()
    {
        static void Stamp(PortaqorBuilder p) => p.StampOriginator("smp_case", onCreate: "smp_requestedby");

        Assert.Contains("StampOriginator", TestModel.OneProblem(p => { Stamp(p); Case(p, Privilege.Write).Lookup("smp_requestedby", "contact").Handle(NothingFor); }), StringComparison.Ordinal);
        Assert.Contains("StampOriginator", TestModel.OneProblem(p =>
        {
            Stamp(p);
            p.Operation<CaseInput, None>("a").OnCreate("smp_case").Under("smp_requestedby", "contact", input => input.CaseId).Allow(Rule.Baseline()).Handle((_, _, _) => Task.FromResult(None.Value));
        }), StringComparison.Ordinal);
    }

    [Fact]
    public void An_access_path_needs_no_append_to_when_the_only_link_is_the_parent()
    {
        var under = new UnderRule("smp_accountid", "account", _ => Guid.Empty);
        var rules = new DataRules { Label = "a", Rule = Rule.Path("mine"), Target = TargetKind.Create, Table = "smp_case", Named = Privilege.Create, Under = under };
        var link = new LinkRule("smp_regionid", "smp_region", null, Rule.Path("mine"));

        Assert.Equal(Privilege.Create | Privilege.AppendTo, rules.Required);
        Assert.Equal(Privilege.Create, rules.ForPath(Privilege.AppendTo));
        Assert.Equal(Privilege.Create, rules.ForPath(Privilege.Create));
        Assert.Equal(Privilege.Read, rules.ForPath(Privilege.Read));
        // A second link is not proven by the path, and neither is one without a parent.
        Assert.Equal(Privilege.AppendTo, (rules with { Lookups = [link] }).ForPath(Privilege.AppendTo));
        Assert.Equal(Privilege.AppendTo, (rules with { Links = [link] }).ForPath(Privilege.AppendTo));
        Assert.Equal(Privilege.AppendTo, (rules with { Under = null, Lookups = [link] }).ForPath(Privilege.AppendTo));
        // Baseline beside the path is still asked for it.
        Assert.Equal(Privilege.Create | Privilege.AppendTo, (rules with { Rule = Rule.All(Rule.Baseline(), Rule.Path("mine")) }).Required);
    }

    [Fact]
    public void A_watched_row_is_checked_with_read()
    {
        var jobs = TestModel.Valid(p =>
        {
            p.Job<CaseInput, None>("on").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Allow(Rule.Baseline()).Handle((_, _, _) => Task.FromResult(None.Value));
            p.Job<None, None>("without").WithoutRecord("r").Allow(Rule.SignedIn()).Handle(Nothing);
        }).Jobs;

        Assert.Equal((Privilege.Read, Privilege.Write), (jobs["on"].Watch.Named, jobs["on"].Cancel.Named));
        Assert.Equal(Privilege.None, jobs["without"].Watch.Named);
    }

    [Fact]
    public void Protected_columns_and_tables_stop_startup()
    {
        Assert.Contains("StampOriginator", TestModel.OneProblem(p =>
        {
            p.StampOriginator("smp_case", onCreate: "smp_requestedby");
            Case(p, Privilege.Write).Writes("smp_requestedby").Handle(NothingFor);
        }), StringComparison.Ordinal);
        foreach (var (table, column) in new[]
        {
            ("contact", "adx_identity_passwordhash"), ("contact", "adx_confirmremovepassword"), ("smp_case", "_smp_accountid_value"), ("smp_case", "Smp_Title"),
        })
        {
            Assert.Contains($"'{column}'", TestModel.OneProblem(p => p.Operation<CaseInput, None>("a").OnRecord(table, input => input.CaseId, Privilege.Read)
                .Allow(Rule.Baseline()).Reads(column).Handle(NothingFor)), StringComparison.Ordinal);
        }

        Assert.Empty(TestModel.Create(p => Case(p, Privilege.Read).ReadsFrom("systemuser", "fullname").Handle(NothingFor)).Problems);
        Assert.Contains("only the name", TestModel.OneProblem(p => Case(p, Privilege.Read).ReadsFrom("systemuser", "internalemailaddress").Handle(NothingFor)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("adx_webrole")]
    [InlineData("adx_invitation")]
    [InlineData("adx_externalidentity")]
    [InlineData("adx_entitypermission")]
    [InlineData("powerpagecomponent")]
    [InlineData("mspp_website")]
    [InlineData("systemuserroles")]
    [InlineData("systemuser")]
    public void A_table_with_credentials_or_permissions_is_exposed_nowhere(string table)
    {
        foreach (var register in new Action<PortaqorBuilder>[]
        {
            p => p.Operation<CaseInput, None>("a").OnRecord(table, input => input.CaseId, Privilege.Read).Allow(Rule.Baseline()).Handle(NothingFor),
            p => p.Operation<None, None>("a").OnList(table).Allow(Rule.Baseline()).Handle((_, _, _) => Task.FromResult(None.Value)),
            p => p.Operation<None, None>("a").OnCreate(table).Allow(Rule.Baseline()).Handle((_, _, _) => Task.FromResult(None.Value)),
            p => p.Job<CaseInput, None>("a").OnRecord(table, input => input.CaseId, Privilege.Read).Allow(Rule.Baseline()).Handle((_, _, _) => Task.FromResult(None.Value)),
            p => Case(p, Privilege.Read).ReadsFrom(table, "createdon").Handle(NothingFor),
            p => Case(p, Privilege.Write).Lookup("smp_otherid", table).Handle(NothingFor),
            p => Case(p, Privilege.Write).Links("smp_case_other", table).Handle(NothingFor),
            p => p.CatchUp("a", table).Reads("createdon").Every("0 3 * * *").Handle((_, _, _) => Task.CompletedTask),
            p => p.Files("a", table).Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.List),
            p => p.Scope("a").OnRecord(table).Allow(Rule.Baseline()),
            p => p.Operation<CaseInput, None>("a").OnCreate("smp_case").Allow(Rule.Baseline()).Under("smp_parentid", table, input => input.CaseId).Handle((_, _, _) => Task.FromResult(None.Value)),
            p => p.StampOriginator(table, onCreate: "createdon"),
        })
        {
            Assert.Contains(TestModel.Create(register).Problems, problem => problem.Contains($"'{table}'", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("adx_identity_passwordhash")]
    [InlineData("adx_modifiedbyipaddress")]
    public void A_column_for_signing_in_is_declared_nowhere(string column)
    {
        foreach (var register in new Action<PortaqorBuilder>[]
        {
            p => p.Operation<CaseInput, None>("a").OnRecord("contact", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline()).Reads(column).Handle(NothingFor),
            p => p.Operation<None, None>("a").OnList("contact").Allow(Rule.Baseline()).Reads(column).Handle((_, _, _) => Task.FromResult(None.Value)),
            p => p.Job<CaseInput, None>("a").OnRecord("contact", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline()).Reads(column).Handle((_, _, _) => Task.FromResult(None.Value)),
            p => Case(p, Privilege.Read).ReadsFrom("contact", column).Handle(NothingFor),
            p => p.Operation<CaseInput, None>("a").OnRecord("contact", input => input.CaseId, Privilege.Write).Allow(Rule.Baseline()).Writes(column).Handle(NothingFor),
            p => p.Operation<CaseInput, None>("a").OnRecord("contact", input => input.CaseId, Privilege.Write).Allow(Rule.Baseline()).Lookup(column, "account").Handle(NothingFor),
            p => p.Operation<CaseInput, None>("a").OnRecord("contact", input => input.CaseId, Privilege.Read).Allow(Rule.Custom<Evaluator>(column)).Handle(NothingFor),
            p => p.Operation<CaseInput, None>("a").OnCreate("contact").Allow(Rule.Baseline()).Under(column, "account", input => input.CaseId).Handle((_, _, _) => Task.FromResult(None.Value)),
            p => p.CatchUp("a", "contact").Reads(column).Every("0 3 * * *").Handle((_, _, _) => Task.CompletedTask),
            p => p.StampOriginator("contact", onUpdate: column),
            p => p.ContactCards(column),
        })
        {
            Assert.Contains(TestModel.Create(register).Problems, problem => problem.Contains($"'{column}'", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Contacts_are_described_with_registered_columns_only()
    {
        Assert.Null(TestModel.Create(_ => { }).Registrations!.ContactCards);
        var cards = TestModel.Create(p => p.ContactCards("fullname", "emailaddress1")).Registrations!.ContactCards!;
        Assert.Equal(["emailaddress1", "fullname"], cards.Columns.Order());
        Assert.Equal(TimeSpan.FromMinutes(5), cards.MaxAge);

        Assert.Contains("at least one column", TestModel.OneProblem(p => p.ContactCards()), StringComparison.Ordinal);
        Assert.Contains("not the logical name", TestModel.OneProblem(p => p.ContactCards("Full Name")), StringComparison.Ordinal);
        Assert.Contains("registered 2 times", TestModel.OneProblem(p => p.ContactCards("fullname").ContactCards("lastname")), StringComparison.Ordinal);
        Assert.Contains("from one second to one hour", TestModel.OneProblem(p => p.ContactCards(TimeSpan.Zero, "fullname")), StringComparison.Ordinal);
        Assert.Contains("from one second to one hour", TestModel.OneProblem(p => p.ContactCards(TimeSpan.FromHours(2), "fullname")), StringComparison.Ordinal);
    }

    [Fact]
    public void A_list_with_baseline_or_something_else_starts_on_an_enhanced_site()
    {
        static ListStart Start(PortaqorBuilder p) => new(p.Operation<None, None>("a").OnList("smp_case").Allow(Rule.Any(Rule.Baseline(), Rule.Custom<Evaluator>())));

        Assert.Empty(TestModel.Create(p => Start(p).Builder.Handle((_, _, _) => Task.FromResult(None.Value)), TestModel.Named()).Problems);
    }

    [Fact]
    public void An_access_path_must_exist_and_lead_to_the_table()
    {
        (string, string?)[] path =
        [
            ("Portaqor:AccessPaths:region:Target", "account"), ("Portaqor:AccessPaths:region:Allows", "read"),
            ("Portaqor:AccessPaths:region:Steps:0:To", "account"), ("Portaqor:AccessPaths:region:Steps:0:Via", "parentcustomerid"),
        ];
        static void Register(PortaqorBuilder p) => p.Operation<CaseInput, None>("a").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Path("region")).Handle(NothingFor);

        Assert.Contains("is not in Portaqor:AccessPaths", TestModel.OneProblem(Register), StringComparison.Ordinal);
        Assert.Contains("leads to 'account'", TestModel.OneProblem(Register, null, path), StringComparison.Ordinal);
    }

    [Fact]
    public void Sites_are_resolved_and_unknown_ones_refused()
    {
        var operation = TestModel.Valid(p => Simple(p, "a", "partners", "shop"), TestModel.Named()).Operations["a"];
        Assert.Equal(["partners", "shop"], operation.Sites.Select(site => site.Name).Order(StringComparer.Ordinal));
        Assert.Contains("'nowhere'", TestModel.OneProblem(p => Simple(p, "a", "nowhere"), TestModel.Named()), StringComparison.Ordinal);
    }

    [Fact]
    public void An_input_without_declared_fields_stops_startup() =>
        Assert.Contains("operation a: the type Open cannot be used", TestModel.OneProblem(p => p.Operation<Open, None>("a").WithoutRecord("r").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(None.Value))), StringComparison.Ordinal);

    [Fact]
    public void A_job_reads_its_older_versions()
    {
        var job = TestModel.Valid(p => p.Job<Approval, None>("a", version: 3).WithoutRecord("r").Allow(Rule.SignedIn())
            .FromVersion(1, old => new JsonObject { ["ok"] = old["yes"]!.DeepClone() })
            .FromVersion(2, old => new JsonObject { ["ok"] = old["okay"]!.DeepClone() })
            .Handle((_, _, _) => Task.FromResult(None.Value))).Jobs["a"];

        Assert.Equal((1, 3), (job.OldestVersion, job.Version));
        Assert.Equal(new Approval(true), job.ReadStored(1, Encoding.UTF8.GetBytes("""{"yes":true}"""), null!));
        Assert.Equal(new Approval(true), job.ReadStored(2, Encoding.UTF8.GetBytes("""{"okay":true}"""), null!));
        Assert.Equal(new Approval(true), job.ReadStored(3, Encoding.UTF8.GetBytes("""{"ok":true,"later":1}"""), null!));
        Assert.Contains("FromVersion", TestModel.OneProblem(p => p.Job<None, None>("a", version: 3).WithoutRecord("r").Allow(Rule.SignedIn()).FromVersion(1, old => old).Handle(Nothing)), StringComparison.Ordinal);
    }

    [Fact]
    public void Fresh_submission_is_opt_in_and_cannot_reuse_a_file_or_public_authorization()
    {
        var jobs = TestModel.Valid(p =>
        {
            p.Job<None, None>("normal").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(Nothing);
            p.Job<None, None>("fresh").WithoutRecord("test").Allow(Rule.SignedIn()).Resubmittable().Handle(Nothing);
        }).Jobs;
        Assert.False(jobs["normal"].Resubmittable);
        Assert.True(jobs["fresh"].Resubmittable);
        Assert.Contains("Resubmittable", TestModel.OneProblem(p =>
            p.Job<None, None>("visitor").WithoutRecord("test").Allow(Rule.Custom<Evaluator>()).StartableByPages().Public(Limits, _ => "x")
                .Resubmittable().Handle(Nothing)), StringComparison.Ordinal);
        Assert.Contains("Resubmittable", TestModel.OneProblem(p =>
            p.Job<None, None>("with-file").WithoutRecord("test").Allow(Rule.SignedIn()).AcceptsFile(1, ".txt").Resubmittable().Handle(Nothing)), StringComparison.Ordinal);
    }

    [Fact]
    public void One_job_at_a_time_has_a_key_of_its_input()
    {
        var job = TestModel.Valid(p => p.Job<Approval, None>("text").WithoutRecord("r").Allow(Rule.SignedIn()).OneAtATime(input => input.Ok ? new string('k', 200) : null).Handle((_, _, _) => Task.FromResult(None.Value))).Jobs["text"];
        Assert.Equal(32, job.SingleKeyOf(new Approval(true))!.Length);
        Assert.Null(job.SingleKeyOf(new Approval(false)));

        var id = Guid.NewGuid();
        JobDefinition Case(Func<JobBuilder<JobContext, CaseInput, None>, JobBuilder<JobContext, CaseInput, None>> limit) =>
            TestModel.Valid(p => limit(p.Job<CaseInput, None>("a").WithoutRecord("r").Allow(Rule.SignedIn())).Handle((_, _, _) => Task.FromResult(None.Value))).Jobs["a"];
        var byId = Case(builder => builder.OneAtATime(input => input.CaseId)).SingleKeyOf(new CaseInput(id, null, null));
        Assert.Equal(byId, Case(builder => builder.OneAtATime(input => input.CaseId.ToString())).SingleKeyOf(new CaseInput(id, Guid.NewGuid(), null)));
        Assert.NotEqual(byId, Case(builder => builder.OneAtATime(input => input.CaseId)).SingleKeyOf(new CaseInput(Guid.NewGuid(), null, null)));
        Assert.Null(Case(builder => builder).SingleKeyOf(new CaseInput(id, null, null)));

        var exception = Assert.Throws<PortaqorException>(() => Case(builder => builder.OneAtATime(_ => new string('k', 201))).SingleKeyOf(new CaseInput(id, null, null)));
        Assert.Equal(ErrorCode.Invalid, exception.Code);
        Assert.DoesNotContain("kk", exception.Message, StringComparison.Ordinal);
        Assert.Contains("OneAtATime", TestModel.OneProblem(p => p.Job<Approval, None>("a").WithoutRecord("r").Allow(Rule.SignedIn()).OneAtATime(_ => "a").OneAtATime(_ => "b")
            .Handle((_, _, _) => Task.FromResult(None.Value))), StringComparison.Ordinal);
        Assert.Contains("does not fit", TestModel.OneProblem(p =>
        {
            p.Job<Approval, None>("job").WithoutRecord("r").Allow(Rule.Systems()).OneAtATime(_ => new string('k', 201)).Handle((_, _, _) => Task.FromResult(None.Value));
            p.Schedule("n", "0 3 * * *", "UTC").Starts("job", new Approval(true));
        }), StringComparison.Ordinal);
    }

    [Fact]
    public void Work_that_must_not_overlap_has_a_lock_with_a_name_and_a_key()
    {
        var model = TestModel.Valid(p =>
        {
            p.Job<Approval, None>("a").WithoutRecord("r").Allow(Rule.SignedIn()).Exclusive("order", input => input.Ok ? "k" : null).Handle((_, _, _) => Task.FromResult(None.Value));
            p.Job<Approval, None>("b").WithoutRecord("r").Allow(Rule.SignedIn()).Exclusive("other", _ => "k").Handle((_, _, _) => Task.FromResult(None.Value));
            p.Operation<Approval, None>("c").WithoutRecord("r").Allow(Rule.SignedIn()).Exclusive("order", _ => "k").Handle((_, _, _) => Task.FromResult(None.Value));
        });
        var (a, b, c) = (model.Jobs["a"].LockOf(new Approval(true))!, model.Jobs["b"].LockOf(new Approval(true))!, model.Operations["c"].LockOf(new Approval(true))!);
        Assert.Equal(a.Hash, c.Hash);
        Assert.NotEqual(a.Hash, b.Hash);
        Assert.Null(model.Jobs["a"].LockOf(new Approval(false)));

        static JobBuilder<JobContext, Approval, None> Job(PortaqorBuilder p) => p.Job<Approval, None>("job").WithoutRecord("r").Allow(Rule.Systems());
        static Task<None> Nothing(JobContext context, Approval input, CancellationToken cancellationToken) => Task.FromResult(None.Value);
        var tooLong = Assert.Throws<PortaqorException>(() => TestModel.Valid(p => Job(p).Exclusive("order", _ => new string('k', 201)).Handle(Nothing)).Jobs["job"].LockOf(new Approval(true)));
        Assert.Equal(ErrorCode.Invalid, tooLong.Code);
        Assert.DoesNotContain("kk", tooLong.Message, StringComparison.Ordinal);
        Assert.Contains("Exclusive", TestModel.OneProblem(p => Job(p).Exclusive("an order", _ => "k").Handle(Nothing)), StringComparison.Ordinal);
        Assert.Contains("whenBusy", TestModel.OneProblem(p => Job(p).Exclusive("order", _ => "k", (WhenBusy)7).Handle(Nothing)), StringComparison.Ordinal);
        Assert.Contains("Exclusive", TestModel.OneProblem(p => Job(p).Exclusive("order", _ => "k").Exclusive("other", _ => "k").Handle(Nothing)), StringComparison.Ordinal);
        Assert.Contains("ReadOnly", TestModel.OneProblem(p => p.Operation<Approval, None>("o").WithoutRecord("r").Allow(Rule.SignedIn()).ReadOnly().Exclusive("order", _ => "k")
            .Handle((_, _, _) => Task.FromResult(None.Value))), StringComparison.Ordinal);
        Assert.Contains("does not fit", TestModel.OneProblem(p =>
        {
            Job(p).Exclusive("order", _ => new string('k', 201)).Handle(Nothing);
            p.Schedule("n", "0 3 * * *", "UTC").Starts("job", new Approval(true));
        }), StringComparison.Ordinal);
    }

    [Fact]
    public void A_job_can_use_its_own_direct_notice_and_end_work_limits()
    {
        var model = TestModel.Valid(p =>
        {
            p.Job<None, None>("a").WithoutRecord("r").Allow(Rule.SignedIn()).NotifyStarter().Handle((_, _, _) => Task.FromResult(None.Value));
            p.Job<None, None>("b").WithoutRecord("r").Allow(Rule.SignedIn())
                .NotifyStarter(new JobNoticeOptions { MessageName = "b.done", Delivery = LiveDelivery.AllTabs, IncludeRecord = false })
                .EndLimits(TimeSpan.FromMinutes(2), runningPerSite: 1).Handle((_, _, _) => Task.FromResult(None.Value));
        });
        Assert.Equal(LiveDelivery.AllTabs, model.Messages["b.done"].Delivery);
        Assert.Equal(LiveDelivery.OneActiveTab, model.Messages["job.ended"].Delivery);
        var notice = model.Jobs["b"].NoticeFor(JobEnd.Denied);
        Assert.Null(notice!.Create(Guid.NewGuid(), "b", "denied", null, null, new RowReference("smp_case", Guid.NewGuid())).Record);
        Assert.Equal(TimeSpan.FromMinutes(2), model.Jobs["b"].EndTimeLimit);
        Assert.Equal(1, model.Jobs["b"].EndAtMost);
    }

    [Fact]
    public void Invalid_job_policies_cannot_start_a_worker()
    {
        static string Problem(Action<JobBuilder<JobContext, None, None>> configure) => TestModel.OneProblem(p =>
        {
            var job = p.Job<None, None>("a").WithoutRecord("r").Allow(Rule.SignedIn());
            configure(job);
            job.Handle((_, _, _) => Task.FromResult(None.Value));
        });

        Assert.Contains("RetryDelays", Problem(job => job.RetryDelays([])), StringComparison.Ordinal);
        Assert.Contains("RetryDelays", Problem(job => job.RetryDelays([TimeSpan.Zero])), StringComparison.Ordinal);
        Assert.Contains("RetryDelays", Problem(job => job.RetryDelays([TimeSpan.FromSeconds(1)], double.NaN)), StringComparison.Ordinal);
        Assert.Contains("EndRetryDelays", Problem(job => job.EndRetryDelays([TimeSpan.FromMinutes(1)])), StringComparison.Ordinal);
        Assert.Contains("OutageDelays", Problem(job => job.OutageDelays(Backoff.Every(TimeSpan.FromDays(2)))), StringComparison.Ordinal);
        Assert.Contains("OutageDelays", Problem(job => job.OutageDelays(Backoff.Every(TimeSpan.FromSeconds(1)), 1)), StringComparison.Ordinal);
        Assert.Contains("ReleaseLockWhileWaiting", Problem(job => job.Input<None>("answer").ReleaseLockWhileWaiting()), StringComparison.Ordinal);
        Assert.Contains("ReleaseLockWhileWaiting", Problem(job => job.Exclusive("order", _ => "key").Input<None>("answer").ReleaseLockWhileWaiting("unknown")), StringComparison.Ordinal);
        Assert.Contains("ReleaseLockBeforeEndHandler", Problem(job => job.Exclusive("order", _ => "key").NotifyStarter().ReleaseLockBeforeEndHandler()), StringComparison.Ordinal);
        Assert.Contains("EndAttempts", Problem(job => job.NotifyStarter().EndAttempts(0)), StringComparison.Ordinal);
        Assert.Contains("EndLimits", Problem(job => job.NotifyStarter().EndLimits(TimeSpan.Zero)), StringComparison.Ordinal);
        Assert.Contains("NotifyStarter", Problem(job => job.NotifyStarter(new JobNoticeOptions { Outcomes = [] })), StringComparison.Ordinal);
        Assert.Contains("OnEnded", Problem(job => job.OnEnded([(JobEnd)999], (_, _, _) => Task.CompletedTask)), StringComparison.Ordinal);
        Assert.Contains("direct", TestModel.OneProblem(p => p.Broadcast<JobEnded>("private").Job<None, None>("a").WithoutRecord("r").Allow(Rule.SignedIn())
            .NotifyStarter(new JobNoticeOptions { MessageName = "private", Delivery = LiveDelivery.AllTabs }).Handle((_, _, _) => Task.FromResult(None.Value))), StringComparison.Ordinal);
    }

    [Fact]
    public void The_message_about_the_end_of_a_job_has_one_delivery()
    {
        static Task<None> Nothing(JobContext context, None input, CancellationToken cancellationToken) => Task.FromResult(None.Value);
        PortaqorBuilder Two(PortaqorBuilder p, LiveDelivery first, LiveDelivery second)
        {
            p.Job<None, None>("a").WithoutRecord("r").Allow(Rule.SignedIn()).NotifyStarter(first).Handle(Nothing);
            p.Job<None, None>("b").WithoutRecord("r").Allow(Rule.SignedIn()).NotifyStarter(second).Handle(Nothing);
            return p;
        }

        TestModel.Valid(p => Two(p, LiveDelivery.AllTabs, LiveDelivery.AllTabs));
        var both = TestModel.Valid(p => Two(p.Broadcast<JobEnded>("custom"), LiveDelivery.OneActiveTab, LiveDelivery.OneActiveTab));
        Assert.False(both.Messages["job.ended"].IsBroadcast);
        Assert.True(both.Messages["custom"].IsBroadcast);
        Assert.Contains("NotifyStarter", TestModel.OneProblem(p => Two(p, LiveDelivery.AllTabs, LiveDelivery.OneActiveTab)), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => Rule.Callers("ended"));
    }

    [Fact]
    public void A_schedule_is_checked_with_its_job()
    {
        static void Job(PortaqorBuilder p, Rule rule) => p.Job<Approval, None>("job").WithoutRecord("r").Allow(rule).AtMost(2).Handle((_, _, _) => Task.FromResult(None.Value));

        var schedule = TestModel.Valid(p =>
        {
            Job(p, Rule.Systems());
            p.Schedule("nightly", "0 3 * * *", "Europe/Kyiv").Starts("job", new Approval(true)).MissedRuns(Missed.RunOnce);
        }).Schedules["nightly"];
        Assert.Equal("""{"ok":true}""", Encoding.UTF8.GetString(schedule.Input!));

        Assert.Contains("Rule.Systems()", TestModel.OneProblem(p => { Job(p, Rule.SignedIn()); p.Schedule("n", "0 3 * * *", "UTC").Starts("job", new Approval(true)); }), StringComparison.Ordinal);
        Assert.Contains("cron", TestModel.OneProblem(p => { Job(p, Rule.Systems()); p.Schedule("n", "0 3 * *", "UTC").Starts("job", new Approval(true)); }), StringComparison.Ordinal);
        Assert.Contains("MissedRuns", TestModel.OneProblem(p => { Job(p, Rule.Systems()); p.Schedule("n", "0 3 * * *", "UTC").Starts("job", new Approval(true)).MissedRuns((Missed)99); }), StringComparison.Ordinal);
        Assert.Contains("StartWithin", TestModel.OneProblem(p => { Job(p, Rule.Systems()); p.Schedule("n", "0 3 * * *", "UTC").Starts("job", new Approval(true)).StartWithin(TimeSpan.Zero); }), StringComparison.Ordinal);
        Assert.Contains("StartWithin", TestModel.OneProblem(p =>
        {
            Job(p, Rule.Systems());
            p.Schedule("n", "0 3 * * *", "UTC").Starts("job", new Approval(true)).StartWithin(TimeSpan.FromMinutes(1)).MissedRuns(Missed.RunOnce);
        }), StringComparison.Ordinal);
        Assert.Contains("time zone", TestModel.OneProblem(p => { Job(p, Rule.Systems()); p.Schedule("n", "0 3 * * *", "Kyiv").Starts("job", new Approval(true)); }), StringComparison.Ordinal);
        Assert.Contains("does not fit", TestModel.OneProblem(p => { Job(p, Rule.Systems()); p.Schedule("n", "0 3 * * *", "UTC").Starts("job", None.Value); }), StringComparison.Ordinal);
        Assert.Contains("OnSites is required", TestModel.OneProblem(p => { Job(p, Rule.Systems()); p.Schedule("n", "0 3 * * *", "UTC").Starts("job", new Approval(true)); }, TestModel.Named()), StringComparison.Ordinal);
    }

    [Fact]
    public void A_scheduled_record_job_must_name_its_row_before_the_worker_checks_access()
    {
        var input = new CaseInput(Guid.NewGuid(), null, null);
        var problem = TestModel.OneProblem(p =>
        {
            p.Job<CaseInput, None>("review").OnRecord("smp_case", Privilege.Read)
                .Allow(Rule.All(Rule.Systems(), Rule.Custom<Evaluator>())).Handle((_, _, _) => Task.FromResult(None.Value));
            p.Schedule("daily", "0 3 * * *", "UTC").Starts("review", input);
        });
        Assert.Contains("OnRecord", problem, StringComparison.Ordinal);
        TestModel.Valid(p =>
        {
            p.Job<CaseInput, None>("review").OnRecord("smp_case", i => i.CaseId, Privilege.Read)
                .Allow(Rule.All(Rule.Systems(), Rule.Custom<Evaluator>())).Handle((_, _, _) => Task.FromResult(None.Value));
            p.Schedule("daily", "0 3 * * *", "UTC").Starts("review", input);
        });
    }

    [Fact]
    public void Files_become_operations_with_the_right_privileges()
    {
        var registrations = TestModel.Valid(p => p.Files("case.files", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.All).Accepts(5, ".pdf"));

        Assert.Equal(["case.files.delete", "case.files.download", "case.files.list", "case.files.replace", "case.files.upload"], registrations.Operations.Keys.Order(StringComparer.Ordinal));
        var upload = registrations.Operations["case.files.upload"];
        Assert.Equal((Privilege.Read | Privilege.Append, false, 5L * 1024 * 1024), (upload.Data.Required, upload.ReadOnly, upload.File!.MaxBytes));
        Assert.True(registrations.Operations["case.files.download"] is { ReadOnly: true, ReturnsFile: true, File: null });
        var notes = registrations.Files["case.files"].Notes;
        Assert.Equal(("annotation", TargetKind.Create, Privilege.Create), (notes[FileActions.Upload].Table, notes[FileActions.Upload].Target, notes[FileActions.Upload].Named));
        Assert.Equal(Privilege.Read | Privilege.Delete, notes[FileActions.Delete].Required);
        // The note is a child of the record: Append To on itself, and Append is asked of the record.
        Assert.Equal(Privilege.Create | Privilege.AppendTo, notes[FileActions.Upload].Required);
    }

    [Theory]
    [InlineData(true, "00:00:00", null, 0)]
    [InlineData(false, "00:00:00", 30, 0)]
    [InlineData(true, "00:00:30", 0, 0)]
    [InlineData(false, "00:00:30", 5, 5)]
    [InlineData(true, "00:00:05", 30, 5)]
    public void Every_file_action_and_note_rule_uses_the_shorter_record_limit(bool byPortal, string host, int? requested, int expected)
    {
        var registrations = TestModel.Valid(p =>
        {
            var files = p.Files("case.files", "smp_case").Allow(Rule.Baseline()).Notes(byPortal ? Rule.Baseline() : Rule.SignedIn())
                .Can(FileActions.All).Accepts(5, ".pdf");
            if (requested is { } seconds) files.MaxRecordAge(TimeSpan.FromSeconds(seconds));
        }, changes: [("Portaqor:Decisions:MaxRecordAge", host)]);
        var rules = registrations.Operations.Values.Select(operation => operation.Data).Concat(registrations.Files["case.files"].Notes.Values).ToList();
        Assert.Equal(10, rules.Count);
        Assert.All(rules, rule => Assert.Equal(TimeSpan.FromSeconds(expected), rule.MaxRecordAge));
    }

    [Fact]
    public void Files_without_accepted_types_or_actions_stop_startup()
    {
        Assert.Contains("Accepts is required", TestModel.OneProblem(p => p.Files("f", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.Upload)), StringComparison.Ordinal);
        Assert.Contains("Can is required", TestModel.OneProblem(p => p.Files("f", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline())), StringComparison.Ordinal);
        Assert.Contains("'.PDF'", TestModel.OneProblem(p => p.Files("f", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.List).Accepts(1, ".PDF")), StringComparison.Ordinal);
        Assert.Contains("alone", TestModel.OneProblem(p => p.Files("f", "smp_case").Allow(Rule.Baseline()).Notes(Rule.All(Rule.Baseline(), Rule.SignedIn())).Can(FileActions.List)), StringComparison.Ordinal);
    }

    [Fact]
    public void An_event_says_where_its_id_is()
    {
        (string, string?)[] key = [("Portaqor:Callers:erp:KeyHashes:0", "sha256:" + new string('a', 64))];
        static void Register(PortaqorBuilder p, Action<EventBuilder<Approval>> id)
        {
            var added = p.Caller("erp", CallerSignIn.ApiKey("x-key")).Event<Approval>("changed");
            id(added);
            added.Handle((_, _, _) => Task.CompletedTask);
        }

        Assert.Contains("exactly one of EventId", TestModel.OneProblem(p => Register(p, _ => { }), null, key), StringComparison.Ordinal);
        Assert.Contains("exactly one of EventId", TestModel.OneProblem(p => Register(p, e => e.EventId(_ => "1").EventIdHeader("x-id")), null, key), StringComparison.Ordinal);
        var registrations = TestModel.Valid(p => Register(p, e => e.EventIdHeader("x-id")), null, key);
        Assert.Equal("hook:erp:changed", registrations.Callers["erp"].Events["changed"].JobType);
    }

    [Fact]
    public void A_default_literal_still_selects_the_boolean_argument_of_dataverse_event()
    {
        var registrations = TestModel.Valid(p =>
            p.Caller("rows", CallerSignIn.ApiKey("x-key")).DataverseEvent("event", default).Handle((_, _, _) => Task.CompletedTask),
            null, ("Portaqor:Callers:rows:KeyHashes:0", "sha256:" + new string('a', 64)));

        var definition = registrations.Callers["rows"].Events["event"];
        Assert.False(definition.IgnoresOwnChanges);
        Assert.Null(definition.Table);
        // Existing integrations can still find this method by name alone.
        Assert.NotNull(typeof(CallerBuilder).GetMethod(nameof(CallerBuilder.DataverseEvent)));
    }

    [Theory]
    [InlineData("X-Key")]
    [InlineData("aUthorization")]
    [InlineData("Proxy-Authorization")]
    [InlineData("Cookie")]
    public void Stored_event_ids_cannot_come_from_credential_headers(string header)
    {
        var problem = TestModel.OneProblem(p =>
            p.Caller("erp", CallerSignIn.ApiKey("x-key")).Event<Approval>("changed").EventIdHeader(header).Handle((_, _, _) => Task.CompletedTask),
            null, ("Portaqor:Callers:erp:KeyHashes:0", "sha256:" + new string('a', 64)));
        Assert.Contains("credential", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_dataverse_action_names_one_message_and_its_inputs_and_owns_the_event_id()
    {
        (string, string?)[] settings = [("Portaqor:Callers:actions:KeyHashes:0", "sha256:" + new string('a', 64))];
        static CallerBuilder Caller(PortaqorBuilder p) => p.Caller("actions", CallerSignIn.ApiKey("x-key"));

        Assert.Contains("Dataverse message name", TestModel.OneProblem(p =>
            Caller(p).DataverseAction<Approval>("review", "*").Handle((_, _, _) => Task.CompletedTask), null, settings), StringComparison.Ordinal);
        Assert.Contains("declared input parameters", TestModel.OneProblem(p =>
            Caller(p).DataverseAction<Dictionary<string, string>>("review", "smp_Review").Handle((_, _, _) => Task.CompletedTask), null, settings), StringComparison.Ordinal);
        Assert.Contains("the event ID is known", TestModel.OneProblem(p =>
            Caller(p).DataverseAction<Approval>("review", "smp_Review").EventIdHeader("id").Handle((_, _, _) => Task.CompletedTask), null, settings), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("webhook")]
    [InlineData("ended")]
    public void No_caller_has_the_name_of_work_that_Portaqor_starts_itself(string name) =>
        Assert.Contains("Choose another one", TestModel.OneProblem(
            p => p.Caller(name, CallerSignIn.ApiKey("x-key")).Event<Approval>("changed").EventIdHeader("x-id").Handle((_, _, _) => Task.CompletedTask),
            null,
            ($"Portaqor:Callers:{name}:KeyHashes:0", "sha256:" + new string('a', 64))), StringComparison.Ordinal);

    [Fact]
    public void Callers_services_and_endpoints_must_match_the_configuration()
    {
        Assert.Contains("Portaqor:Services:erp is required", TestModel.OneProblem(p => p.Service("erp", ServiceSignIn.None())), StringComparison.Ordinal);
        Assert.Contains("Portaqor:Services:erp:Key is required", TestModel.OneProblem(p => p.Service("erp", ServiceSignIn.ApiKey("x-key")), null, ("Portaqor:Services:erp:Url", "https://erp.example.com")), StringComparison.Ordinal);
        Assert.Equal("Portaqor:Services:erp is configured but not registered.", TestModel.OneProblem(null, null, ("Portaqor:Services:erp:Url", "https://erp.example.com")));
        Assert.Contains("Portaqor:WebhookEndpoints:erp:Types names 'order.shipped'", TestModel.OneProblem(null, null,
            ("Portaqor:WebhookEndpoints:erp:Url", "https://erp.example.com"), ("Portaqor:WebhookEndpoints:erp:Types", "order.shipped"),
            ("Portaqor:WebhookEndpoints:erp:Secrets", "whsec_" + Convert.ToBase64String(new byte[32]))), StringComparison.Ordinal);
    }

    [Fact]
    public void A_check_of_files_needs_files()
    {
        Assert.Equal("operation test: ChecksFile needs AcceptsFile.", TestModel.OneProblem(
            p => p.Operation<None, None>("test").WithoutRecord("test").Allow(Rule.SignedIn()).ChecksFile<AnyFile>().Handle((_, _, _) => Task.FromResult(None.Value))));
        Assert.Equal("files case.files: ChecksFile needs Accepts.", TestModel.OneProblem(
            p => p.Files("case.files", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.List).ChecksFile<AnyFile>()));
    }

    private sealed class AnyFile : IFileCheck
    {
        public Task<string?> FindProblemAsync(IncomingFile file, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }

    [Fact]
    public void Limits_of_a_service_in_code_replace_the_defaults_and_settings_replace_both()
    {
        const string Path = "Portaqor:Services:erp:";
        static void Register(PortaqorBuilder p) => p.Service("erp", ServiceSignIn.None(), new ServiceLimits { Timeout = TimeSpan.FromMinutes(2), MaxResponseMb = 50 });

        var code = TestModel.Valid(Register, null, (Path + "Url", "https://erp.example.com")).Services["erp"].Settings;
        Assert.Equal((TimeSpan.FromMinutes(2), 16, 50), (code.Timeout, code.MaxParallel, code.MaxResponseMb));
        // Also a setting that says the default.
        var settings = TestModel.Valid(Register, null, (Path + "Url", "https://erp.example.com"), (Path + "MaxResponseMb", "10"), (Path + "MaxParallel", "3")).Services["erp"].Settings;
        Assert.Equal((TimeSpan.FromMinutes(2), 3, 10), (settings.Timeout, settings.MaxParallel, settings.MaxResponseMb));

        Assert.Equal(
            ["service erp: the limit MaxParallel must be from 1 to 1000.", "service erp: the limit MaxResponseMb must be from 1 to 1024.", "service erp: the limit Timeout must be from 00:00:01 to 00:10:00."],
            TestModel.Create(p => p.Service("erp", ServiceSignIn.None(), new ServiceLimits { Timeout = TimeSpan.FromHours(1), MaxParallel = 0, MaxResponseMb = 2000 }), null, (Path + "Url", "https://erp.example.com"), (Path + "MaxResponseMb", "10"))
                .Problems.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(null, "Portaqor:Services:erp:SignIn is required for the sign-in of the service erp.")]
    [InlineData("", "Portaqor:Services:erp:SignIn is required for the sign-in of the service erp.")]
    [InlineData("Kerberos", "Portaqor:Services:erp:SignIn must be one of: ManagedIdentity, ClientCredentials, ApiKey, None.")]
    [InlineData("0", "Portaqor:Services:erp:SignIn must be one of: ManagedIdentity, ClientCredentials, ApiKey, None.")]
    [InlineData("ApiKey", "Portaqor:Services:erp:KeyHeader is required for the sign-in of the service erp.")]
    [InlineData("ApiKey+", "Portaqor:Services:erp:Key is required for the sign-in of the service erp.")]
    [InlineData("ManagedIdentity", "Portaqor:Services:erp:Scope is required for the sign-in of the service erp.")]
    [InlineData("None+", "Portaqor:Services:erp:KeyHeader is only for SignIn ApiKey.")]
    public void A_sign_in_by_setting_needs_what_its_type_needs(string? signIn, string problem)
    {
        // With "+": the settings name the header.
        var problems = TestModel.Create(p => p.Service("erp", ServiceSignIn.FromSettings()), null,
            ("Portaqor:Services:erp:Url", "https://erp.example.com"), ("Portaqor:Services:erp:SignIn", signIn?.TrimEnd('+')), ("Portaqor:Services:erp:KeyHeader", signIn?.EndsWith('+') is true ? "X-Key" : null)).Problems;

        Assert.Equal(problem, Assert.Single(problems));
    }

    [Theory]
    [InlineData("Host", "key")]
    [InlineData("Content-Type", "key")]
    [InlineData("Idempotency-Key", "key")]
    [InlineData("X-Key", "  ")]
    [InlineData("X-Key", "private\r\nvalue")]
    public void A_key_that_cannot_be_sent_is_refused_at_startup(string header, string key)
    {
        var problem = TestModel.OneProblem(p => p.Service("erp", ServiceSignIn.FromSettings()), null,
            ("Portaqor:Services:erp:Url", "https://erp.example.com"), ("Portaqor:Services:erp:SignIn", "ApiKey"),
            ("Portaqor:Services:erp:KeyHeader", header), ("Portaqor:Services:erp:Key", key));

        Assert.Contains("erp", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("private", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Client_credentials_by_setting_name_everything_that_is_missing()
    {
        var problems = TestModel.Create(p => p.Service("erp", ServiceSignIn.FromSettings()), null, ("Portaqor:Services:erp:Url", "https://erp.example.com"), ("Portaqor:Services:erp:SignIn", "clientcredentials")).Problems;

        Assert.Equal(3, problems.Count);
        foreach (var part in (string[])["TokenUrl is required", "ClientId is required", "exactly one of ClientSecret and Certificate"]) Assert.Contains(problems, text => text.Contains(part, StringComparison.Ordinal));
    }

    [Fact]
    public void A_sign_in_that_code_fixes_cannot_be_changed_by_a_setting() =>
        Assert.StartsWith("Portaqor:Services:erp:SignIn has no effect, because the code of the host fixes the sign-in", TestModel.OneProblem(
            p => p.Service("erp", ServiceSignIn.ApiKey("X-Key")), null,
            ("Portaqor:Services:erp:Url", "https://erp.example.com"), ("Portaqor:Services:erp:Key", "key-1"), ("Portaqor:Services:erp:SignIn", "None")), StringComparison.Ordinal);

    [Fact]
    public void The_scope_of_a_token_belongs_to_its_environment() =>
        Assert.Equal("https://main.crm.example.com/.default", new DataverseTokenRequest("main", new Uri("https://main.crm.example.com"), DataversePurpose.Jobs).Scope);

    [Fact]
    public void The_questions_of_a_service_are_kept_from_the_root_of_its_server()
    {
        var registrations = TestModel.Valid(p =>
        {
            // The order does not matter, so a module can say it of a service of the host.
            p.Service("erp").Asks("versions", "v2/items:search").Asks("versions", "a%20b", "prices?api-version=1");
            p.Service("erp", ServiceSignIn.None());
        }, null, ("Portaqor:Services:erp:Url", "https://erp.example.com/api"));

        Assert.Equal(["/api/a%20b", "/api/prices?api-version=1", "/api/v2/items:search", "/api/versions"], registrations.Services["erp"].Questions.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("/versions")]
    [InlineData("//evil.example.com/versions")]
    [InlineData("https://erp.example.com/versions")]
    [InlineData("../versions")]
    [InlineData("./versions")]
    [InlineData("a/../versions")]
    [InlineData("a/%2e%2e/versions")]
    [InlineData("a%252f%252e%252e")]
    [InlineData("a//b")]
    [InlineData("a\\b")]
    [InlineData("versions#part")]
    [InlineData("versions/{id}")]
    [InlineData("a b")]
    [InlineData("?all=1")]
    public void A_question_that_no_request_can_match_is_refused_at_the_start(string? path) =>
        Assert.StartsWith($"service erp: Asks cannot use '{path}'.", TestModel.OneProblem(
            p => p.Service("erp", ServiceSignIn.None()).Service("erp").Asks(path!), null, ("Portaqor:Services:erp:Url", "https://erp.example.com")), StringComparison.Ordinal);

    [Fact]
    public void Questions_need_a_registered_service_and_a_path()
    {
        Assert.Equal("service erp: Asks names a service that is not registered.", TestModel.OneProblem(p => p.Service("erp").Asks("versions")));
        Assert.Equal("service erp: Asks needs at least one path.", TestModel.OneProblem(
            p => p.Service("erp", ServiceSignIn.None()).Service("erp").Asks(), null, ("Portaqor:Services:erp:Url", "https://erp.example.com")));
    }

    [Theory]
    [InlineData("/start-copy")]
    [InlineData("start-copy?id=1")]
    [InlineData("start-copy/{id}")]
    [InlineData("../start-copy")]
    [InlineData("")]
    [InlineData(null)]
    public void A_changing_path_that_no_request_can_have_is_refused_at_the_start(string? path) =>
        Assert.StartsWith($"service erp: Changes cannot use '{path}'.", Problem(p => p.Service("erp").Changes(path!)), StringComparison.Ordinal);

    [Fact]
    public void Changing_paths_need_a_registered_service_and_are_no_questions()
    {
        Assert.Equal("service erp: Changes names a service that is not registered.", TestModel.OneProblem(p => p.Service("erp").Changes("copy")));
        Assert.Equal("service erp: Changes needs at least one path.", Problem(p => p.Service("erp").Changes()));
        Assert.Equal("service erp: '/Copy?all=1' is in Asks and in Changes.", Problem(p => p.Service("erp").Asks("Copy?all=1", "other").Changes("copy")));
    }

    private static string Problem(Action<PortaqorBuilder> register) => TestModel.OneProblem(
        p =>
        {
            p.Service("erp", ServiceSignIn.None());
            register(p);
        },
        null, ("Portaqor:Services:erp:Url", "https://erp.example.com"));

    [Fact]
    public void A_catch_up_gets_a_schedule()
    {
        var registrations = TestModel.Valid(p => p.CatchUp("cases", "smp_case").Reads("smp_title").Every("*/15 * * * *", "UTC").Handle((_, _, _) => Task.CompletedTask));

        var schedule = registrations.Schedules["catchup:cases"];
        Assert.Equal(("catchup:cases", null, Missed.RunOnce), (schedule.JobType, schedule.Input, schedule.Missed));
        Assert.Equal("catchup:cases", registrations.CatchUps["cases"].JobType);
    }

    [Fact]
    public void Each_message_has_its_own_lifetime_and_keeps_its_delivery_modes_upper_limit()
    {
        var messages = TestModel.Valid(p => p.Message<Approval>("default").Message<Approval>("short").KeptFor(TimeSpan.FromSeconds(1))
            .Broadcast<Approval>("long", LiveDelivery.OneActiveTab).KeptFor(TimeSpan.FromHours(2))).Messages;
        Assert.Null(messages["default"].Lifetime);
        Assert.Equal(TimeSpan.FromSeconds(1), messages["short"].Lifetime);
        Assert.Equal(TimeSpan.FromHours(2), messages["long"].Lifetime);
        Assert.Throws<InvalidOperationException>(() => TestModel.Create(p => p.KeptFor(TimeSpan.FromSeconds(1))));
        Assert.Contains("KeptFor", TestModel.OneProblem(p => p.Message<Approval>("bad").KeptFor(TimeSpan.Zero)), StringComparison.Ordinal);
        Assert.Contains("KeptFor", TestModel.OneProblem(p => p.Broadcast<Approval>("bad").KeptFor(TimeSpan.FromMinutes(11))), StringComparison.Ordinal);
    }

    [Fact]
    public void Replay_and_visitor_access_belong_to_individual_messages()
    {
        var messages = TestModel.Valid(p => p.Message<Approval>("default").Message<Approval>("online").WithoutReplay().KeptFor(TimeSpan.FromSeconds(4))
            .Broadcast<Approval>("members", includeVisitors: false).Broadcast<Approval>("public")).Messages;
        Assert.True(messages["default"].Replay);
        Assert.False(messages["online"].Replay);
        Assert.False(messages["members"].IncludeVisitors);
        Assert.True(messages["public"].IncludeVisitors);
        Assert.Throws<InvalidOperationException>(() => TestModel.Create(p => p.WithoutReplay()));
        Assert.Throws<InvalidOperationException>(() => TestModel.Create(p => p.Broadcast<Approval>("bad").NamedRecipientsOnly()));
        Assert.Throws<InvalidOperationException>(() => TestModel.Create(p => p.Message<Approval>("bad").WithoutReplay().WithoutReplay()));
        Assert.Contains("WithoutReplay", TestModel.OneProblem(p => p.Message<Approval>("bad", LiveDelivery.OneActiveTab).WithoutReplay()), StringComparison.Ordinal);
    }

    [Fact]
    public void Messages_and_states_need_their_scopes()
    {
        Assert.Contains("'case' is not registered", TestModel.OneProblem(p => p.Message<Approval>("m", "case")), StringComparison.Ordinal);
        Assert.Contains("'case' is not registered", TestModel.OneProblem(p => p.State<Approval>("s", "case", TimeSpan.FromSeconds(30))), StringComparison.Ordinal);
        Assert.Equal(2, TestModel.Valid(p => p.Message<Approval>("m").Message<Approval>("n")).Messages.Count);
        Assert.Contains("exactly one of OnRecord", TestModel.OneProblem(p => p.Scope("x").OnRecord("smp_case").WithoutRecord("r").Allow(Rule.Baseline())), StringComparison.Ordinal);
    }

    [Fact]
    public void Viewer_roles_need_details_and_a_bounded_explicit_list()
    {
        Assert.Contains("Details", TestModel.OneProblem(p => Viewers(p).ViewerRoles("Agent")), StringComparison.Ordinal);
        Assert.Contains("ViewerRoles", Problem(scope => scope.ViewerRoles()), StringComparison.Ordinal);
        Assert.Contains("ViewerRoles", Problem(scope => scope.ViewerRoles(" ")), StringComparison.Ordinal);
        Assert.Contains("ViewerRoles", Problem(scope => scope.ViewerRoles([.. Enumerable.Range(1, 65).Select(i => $"role{i}")])), StringComparison.Ordinal);
        Assert.Contains("ViewerRoles", Problem(scope => scope.ViewerRoles(TimeSpan.FromSeconds(-1), "Agent")), StringComparison.Ordinal);
        Assert.Contains("ViewerRoles", Problem(scope => scope.ViewerRoles(TimeSpan.FromHours(2), "Agent")), StringComparison.Ordinal);
        Assert.Contains("called twice", Problem(scope => scope.ViewerRoles("A").ViewerRoles("B")), StringComparison.Ordinal);

        static ScopeBuilder Viewers(PortaqorBuilder p) => p.Scope("case").WithoutRecord("room").Allow(Rule.SignedIn()).TrackPresence(includeContactIds: true);
        static string Problem(Action<ScopeBuilder> more) => TestModel.OneProblem(p => more(Viewers(p).Details<Approval>()));
    }

    [Fact]
    public void Details_of_contacts_need_their_ids_and_a_short_leave()
    {
        var scope = TestModel.Valid(p => p.Scope("a").WithoutRecord("r").Allow(Rule.SignedIn()).TrackPresence(includeContactIds: true).Details<Approval>()).Scopes["a"];
        Assert.Equal((typeof(Approval), true, TimeSpan.FromSeconds(5)), (scope.Details!.Type, scope.AnnouncesPresence, scope.LeaveAfter));
        Assert.Equal(TimeSpan.FromSeconds(1.2), Valid(scope => scope.TrackPresence(announceChanges: true)).LeaveAfter);
        Assert.Equal(TimeSpan.FromSeconds(30), Valid(scope => scope.TrackPresence(announceChanges: true).LeaveAfter(TimeSpan.FromSeconds(30))).LeaveAfter);

        Assert.Contains("includeContactIds: true", Problem(scope => scope.Details<Approval>()), StringComparison.Ordinal);
        Assert.Contains("includeContactIds: true", Problem(scope => scope.TrackPresence(announceChanges: true).Details<Approval>()), StringComparison.Ordinal);
        Assert.Equal(TimeSpan.Zero, Valid(scope => scope.MaxDecisionAge(TimeSpan.Zero)).MaxDecisionAge);
        Assert.Equal(TimeSpan.FromHours(1), Valid(scope => scope.RecheckEvery(TimeSpan.FromHours(1))).RecheckEvery);
        Assert.Contains("MaxDecisionAge", Problem(scope => scope.MaxDecisionAge(TimeSpan.FromSeconds(-1))), StringComparison.Ordinal);
        Assert.Contains("RecheckEvery", Problem(scope => scope.RecheckEvery(TimeSpan.Zero)), StringComparison.Ordinal);
        Assert.Contains("RecheckEvery", Problem(scope => scope.RecheckEvery(TimeSpan.FromHours(2))), StringComparison.Ordinal);
        Assert.Contains("LeaveAfter needs", Problem(scope => scope.TrackPresence().LeaveAfter(TimeSpan.FromSeconds(3))), StringComparison.Ordinal);
        Assert.Contains("1 to 30 seconds", Problem(scope => scope.TrackPresence(announceChanges: true).LeaveAfter(TimeSpan.FromSeconds(31))), StringComparison.Ordinal);
        Assert.Contains("Details is called twice", Problem(scope => scope.TrackPresence(includeContactIds: true).Details<Approval>().Details<CaseInput>()), StringComparison.Ordinal);

        static ScopeDefinition Valid(Action<ScopeBuilder> more) => TestModel.Valid(p => Scope(p, more)).Scopes["a"];
        static string Problem(Action<ScopeBuilder> more) => TestModel.OneProblem(p => Scope(p, more));
        static void Scope(PortaqorBuilder p, Action<ScopeBuilder> more) => more(p.Scope("a").WithoutRecord("r").Allow(Rule.SignedIn()));
    }

    [Fact]
    public void A_job_is_shown_only_on_scopes_of_its_own_table_and_with_a_rule_for_followers()
    {
        var registered = TestModel.Valid(p =>
        {
            p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());
            Job(p, job => job.ShownOn("case", Rule.Roles("Editor")));
        });
        var shown = Assert.Single(registered.Scopes["case"].ShownJobs);
        Assert.Equal(("export", "smp_case"), (shown.Shown!.Job, shown.Data.Table));
        Assert.Same(shown, Assert.Single(registered.Jobs["export"].ShownOn));
        // What is switched off cannot be seen anywhere.
        Assert.Empty(TestModel.Valid(p =>
        {
            p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());
            Job(p, job => job.ShownOn("case", Rule.Roles("Editor")));
        }, null, ("Portaqor:Disabled:0", "export")).Scopes["case"].ShownJobs);

        foreach (var limit in new[] { 0, 51 })
            Assert.Contains("listLimit", Problem(job => job.ShownOn("case", Rule.Baseline(), listLimit: limit)), StringComparison.Ordinal);
        Assert.Contains("includeStarter", Problem(job => job.ShownOn("case", Rule.Baseline(), includeStarter: true)), StringComparison.Ordinal);
        foreach (var limit in new[] { -1, 1025 })
            Assert.Contains("LiveProgressData", Problem(job => job.LiveProgressData(limit)), StringComparison.Ordinal);
        Assert.Contains("twice", Problem(job => job.LiveProgressData(0).LiveProgressData(1)), StringComparison.Ordinal);
        Assert.Contains("no such scope", Problem(job => job.ShownOn("other", Rule.Baseline())), StringComparison.Ordinal);
        Assert.Contains("called twice", Problem(job => job.ShownOn("case", Rule.Baseline()).ShownOn("case", Rule.SignedIn())), StringComparison.Ordinal);
        Assert.Contains("about a row of 'smp_case', and the scope about one of 'smp_order'", Problem(job => job.ShownOn("order", Rule.Baseline())), StringComparison.Ordinal);
        Assert.Contains("the scope has no table", Problem(job => job.ShownOn("free", Rule.SignedIn())), StringComparison.Ordinal);
        Assert.Contains("Owner is only", Problem(job => job.ShownOn("case", Rule.Owner())), StringComparison.Ordinal);
        Assert.Contains("about no record", TestModel.OneProblem(p =>
        {
            p.Scope("free").WithoutRecord("r").Allow(Rule.SignedIn());
            p.Job<CaseInput, None>("export").WithoutRecord("r").Allow(Rule.SignedIn()).ShownOn("free", Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(None.Value));
        }), StringComparison.Ordinal);

        static string Problem(Action<JobBuilder<RecordJobContext, CaseInput, None>> more) => TestModel.OneProblem(p =>
        {
            p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());
            p.Scope("order").OnRecord("smp_order").Allow(Rule.Baseline());
            p.Scope("free").WithoutRecord("r").Allow(Rule.SignedIn());
            Job(p, more);
        });
        static void Job(PortaqorBuilder p, Action<JobBuilder<RecordJobContext, CaseInput, None>> more)
        {
            var job = p.Job<CaseInput, None>("export").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline());
            more(job);
            job.Handle((_, _, _) => Task.FromResult(None.Value));
        }
    }

    [Fact]
    public void Messages_and_broadcasts_keep_their_delivery_mode_and_original_registration_constraints()
    {
        var defaults = TestModel.Valid(p => p.Message<Approval>("old", []).Broadcast<CaseResult>("public")).Messages;
        Assert.All(defaults.Values, message => Assert.Equal(LiveDelivery.AllTabs, message.Delivery));
        var registered = TestModel.Valid(p =>
        {
            p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());
            p.Message<Approval>("scoped", LiveDelivery.OneActiveTab, "case")
                .Message<CaseInput>("direct", LiveDelivery.OneActiveTab)
                .Broadcast<CaseResult>("announcement", LiveDelivery.OneActiveTab);
        }).Messages;

        Assert.All(registered.Values, message => Assert.Equal(LiveDelivery.OneActiveTab, message.Delivery));
        Assert.Equal("case", Assert.Single(registered["scoped"].Scopes));
        Assert.False(registered["direct"].IsBroadcast);
        Assert.True(registered["announcement"].IsBroadcast);
        Assert.Contains("'missing' is not registered", TestModel.OneProblem(p => p.Message<Approval>("note", LiveDelivery.OneActiveTab, "missing")), StringComparison.Ordinal);
        Assert.Equal(2, TestModel.Valid(p => p.Message<Approval>("note").Broadcast<Approval>("other", LiveDelivery.OneActiveTab)).Messages.Count);
        Assert.Contains("note", TestModel.OneProblem(p => p.Message<Approval>("note").Broadcast<Approval>("note")), StringComparison.Ordinal);
        Assert.Contains("delivery", TestModel.OneProblem(p => p.Message<Approval>("note", (LiveDelivery)42)), StringComparison.Ordinal);
        Assert.Contains("delivery", TestModel.OneProblem(p => p.Broadcast<Approval>("note", (LiveDelivery)42)), StringComparison.Ordinal);
        Assert.Throws<ArgumentNullException>(() => TestModel.Create(p => p.Message<Approval>("note", null!)));
    }

    [Fact]
    public void A_scope_key_must_have_the_form_of_its_scope()
    {
        var scope = TestModel.Valid(p => p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline())).Scopes["case"];

        Assert.True(scope.Accepts(Guid.CreateVersion7()));
        Assert.False(scope.Accepts("lobby"));
        Assert.False(scope.Accepts(Guid.CreateVersion7().ToString("D").ToUpperInvariant()));
    }

    [Fact]
    public void Additional_information_is_checked_and_its_ids_removed()
    {
        var fields = TestModel.Valid(p => p.AdditionalInformation("page", 100).AdditionalInformation("language", 5, "[a-z]{2}|[a-z]{2}-[A-Z]{2}").AdditionalInformation("trace", 100, mayContainIds: true)).Information;

        Assert.Equal("/case?id={id}", fields["page"].Accept("/case?id=10000000-0000-0000-0000-000000000001"));
        Assert.Equal("10000000000000000000000000000001", fields["trace"].Accept("10000000000000000000000000000001"));
        Assert.Null(fields["page"].Accept("a\nb"));
        Assert.Null(fields["page"].Accept(new string('a', 101)));
        Assert.Equal("en-US", fields["language"].Accept("en-US"));
        Assert.Null(fields["language"].Accept("en\n"));
        Assert.Null(fields["language"].Accept("enx"));
        Assert.Contains("backtracking", TestModel.OneProblem(p => p.AdditionalInformation("x", 5, "(?=a)a")), StringComparison.Ordinal);
    }

    [Fact]
    public void The_sign_in_to_dataverse_is_required_once() =>
        Assert.StartsWith("DataverseToken must be called exactly once", TestModel.OneProblem(p => p.DataverseToken((_, _) => throw new InvalidOperationException())), StringComparison.Ordinal);

    [Fact]
    public void Open_registrations_are_listed_for_reviewers()
    {
        var notes = Hosting.RegistrationNotes.Of(TestModel.Create(p =>
        {
            p.Operation<CaseInput, None>("free").WithoutRecord("The ERP checks it.").Allow(Rule.SignedIn()).Handle(NothingFor);
            p.Operation<None, None>("all").OnList("smp_case").Allow(Rule.Roles("A")).Handle((_, _, _) => Task.FromResult(None.Value));
            Simple(p, "plain");
        })).ToList();

        Assert.Equal(2, notes.Count);
        Assert.Contains("operation all opens every row of 'smp_case'", notes[0], StringComparison.Ordinal);
        Assert.Contains("The ERP checks it.", notes[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Optional_response_and_note_storage_can_be_narrowed_without_shortening_the_request_key_window()
    {
        static void Register(PortaqorBuilder p)
        {
            p.Operation<CaseInput, Guid>("save").WithoutRecord("test").Allow(Rule.SignedIn())
                .KeepResultFor(TimeSpan.FromMinutes(1)).LimitAuditNotes(5, 80).Handle((_, _, _) => Task.FromResult(Guid.Empty));
            p.Files("files", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.All)
                .Accepts(1, ".pdf").KeepResultFor(TimeSpan.FromMinutes(30));
            p.LimitResultRetention(TimeSpan.FromMinutes(10)).LimitAuditNotes(2, 100);
        }

        var model = TestModel.Create(Register).Require();
        var operations = model.Registrations.Operations;
        Assert.Equal(TimeSpan.FromMinutes(1), operations["save"].ResultLifetime);
        Assert.Equal(TimeSpan.FromMinutes(10), operations["files.upload"].ResultLifetime);
        Assert.Equal(TimeSpan.FromMinutes(10), operations["files.replace"].ResultLifetime);
        Assert.Equal(new AuditLimits(2, 80), operations["save"].Notes);
        Assert.Equal(new AuditLimits(2, 100), operations["files.upload"].Notes);
        Assert.Equal(TimeSpan.FromDays(1), model.Settings.Retention.RequestKeys);
        Assert.Contains(Hosting.RegistrationNotes.Of(model), line => line.Contains("00:01:00, for repeated calls: save.", StringComparison.Ordinal));
        Assert.Contains("LimitAuditNotes", TestModel.OneProblem(p => p.LimitAuditNotes(-1)), StringComparison.Ordinal);
        Assert.Contains("LimitAuditNotes", TestModel.OneProblem(p => p.LimitAuditNotes(1, 501)), StringComparison.Ordinal);
        Assert.Contains("LimitResultRetention", TestModel.OneProblem(p => p.LimitResultRetention(TimeSpan.FromDays(2))), StringComparison.Ordinal);
        Assert.Contains("KeepResultFor", TestModel.OneProblem(p => p.Operation<CaseInput, Guid>("a").WithoutRecord("test")
            .Allow(Rule.SignedIn()).KeepResultFor(TimeSpan.Zero).Handle((_, _, _) => Task.FromResult(Guid.Empty))), StringComparison.Ordinal);
    }

    [Fact]
    public void An_operation_or_the_whole_host_discards_results_and_the_rest_is_listed_for_reviewers()
    {
        static void Register(PortaqorBuilder p)
        {
            p.Operation<CaseInput, Guid>("by-default").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(Guid.Empty));
            p.Operation<CaseInput, Guid>("discards").WithoutRecord("test").Allow(Rule.SignedIn()).DiscardResult().Handle((_, _, _) => Task.FromResult(Guid.Empty));
            p.Operation<CaseInput, Guid>("keeps").WithoutRecord("test").Allow(Rule.SignedIn()).KeepResult().Handle((_, _, _) => Task.FromResult(Guid.Empty));
            p.Operation<CaseInput, Guid>("reads").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle((_, _, _) => Task.FromResult(Guid.Empty));
            p.Operation<CaseInput, None>("nothing").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(NothingFor);
            p.Files("files", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.All).Accepts(1, ".pdf");
            p.Files("silent", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.All).Accepts(1, ".pdf").DiscardResult();
        }

        static string Stored(Hosting.PortaqorModel model) => string.Join(' ', model.Require().Registrations.Operations.Values.Where(operation => operation.StoresResult).Select(operation => operation.Name).Order(StringComparer.Ordinal));
        static string Discarding(Hosting.PortaqorModel model) => string.Join(' ', model.Registrations.Operations.Values.Where(operation => operation.DiscardsResult).Select(operation => operation.Name).Order(StringComparer.Ordinal));

        var usual = TestModel.Create(Register);
        Assert.Equal("by-default files.replace files.upload keeps", Stored(usual));
        Assert.Contains(Hosting.RegistrationNotes.Of(usual), note => note.StartsWith("PostgreSQL keeps the results of these operations for 1.00:00:00, for repeated calls: by-default, files.replace, files.upload, keeps.", StringComparison.Ordinal));

        // An empty answer tells nothing, so a repeated call goes on getting it.
        var careful = TestModel.Create(p => Register(p.DiscardResults()));
        Assert.Equal("keeps", Stored(careful));
        Assert.DoesNotContain("nothing", Discarding(careful), StringComparison.Ordinal);
        Assert.DoesNotContain("files.delete", Discarding(careful), StringComparison.Ordinal);

        Assert.Contains("never stored", TestModel.OneProblem(p => p.Operation<CaseInput, Guid>("a").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().DiscardResult().Handle((_, _, _) => Task.FromResult(Guid.Empty))), StringComparison.Ordinal);
        Assert.Contains("DiscardResult or KeepResult is called twice", TestModel.OneProblem(p => p.Operation<CaseInput, Guid>("a").WithoutRecord("test").Allow(Rule.SignedIn()).DiscardResult().KeepResult().Handle((_, _, _) => Task.FromResult(Guid.Empty))), StringComparison.Ordinal);
    }

    [Fact]
    public void A_job_or_the_whole_host_discards_what_ended_jobs_hold_and_the_rest_is_listed_for_reviewers()
    {
        static JobBuilder<JobContext, CaseInput, Guid> Job(PortaqorBuilder p, string name) => p.Job<CaseInput, Guid>(name).WithoutRecord("test").Allow(Rule.SignedIn());
        static void Register(PortaqorBuilder p)
        {
            Job(p, "by-default").Handle((_, _, _) => Task.FromResult(Guid.Empty));
            Job(p, "discards").DiscardData(afterFailure: TimeSpan.FromDays(3)).Handle((_, _, _) => Task.FromResult(Guid.Empty));
            Job(p, "keeps").KeepData().Handle((_, _, _) => Task.FromResult(Guid.Empty));
            Job(p, "slow").DiscardData(TimeSpan.FromDays(2)).Handle((_, _, _) => Task.FromResult(Guid.Empty));
        }

        static string Ages(Hosting.PortaqorModel model) => string.Join(", ", model.Require().Registrations.Jobs.Values.Where(job => job.Discards is not null)
            .OrderBy(job => job.Name, StringComparer.Ordinal).Select(job => $"{job.Name} {job.Discards!.Value.After} {job.Discards.Value.AfterFailure}"));

        var usual = TestModel.Create(Register);
        Assert.Equal("discards 00:10:00 3.00:00:00, slow 2.00:00:00 2.00:00:00", Ages(usual));
        Assert.Contains(Hosting.RegistrationNotes.Of(usual), note => note.StartsWith("PostgreSQL keeps the input and result of these jobs for 30.00:00:00 after they end: by-default, keeps.", StringComparison.Ordinal));
        Assert.Equal("by-default 00:10:00 1.00:00:00, discards 00:10:00 3.00:00:00, slow 2.00:00:00 2.00:00:00", Ages(TestModel.Create(p => Register(p.DiscardResults()))));

        Assert.Contains("at least one minute", Problem(job => job.DiscardData(TimeSpan.FromSeconds(59))), StringComparison.Ordinal);
        Assert.Contains("at least as long", Problem(job => job.DiscardData(TimeSpan.FromHours(2), TimeSpan.FromHours(1))), StringComparison.Ordinal);
        Assert.Contains("DiscardData or KeepData is called twice", Problem(job => job.DiscardData().KeepData()), StringComparison.Ordinal);

        static string Problem(Func<JobBuilder<JobContext, CaseInput, Guid>, JobBuilder<JobContext, CaseInput, Guid>> change) =>
            TestModel.OneProblem(p => change(Job(p, "a")).Handle((_, _, _) => Task.FromResult(Guid.Empty)));
    }

    [Fact]
    public void A_live_scope_that_opens_every_row_is_listed_too()
    {
        var notes = Hosting.RegistrationNotes.Of(TestModel.Create(p =>
        {
            p.Scope("open").OnRecord("smp_case").Allow(Rule.SignedIn());
            p.Scope("own").OnRecord("smp_case").Allow(Rule.Baseline());
            p.Scope("keys").WithoutRecord("Names of rooms.").Allow(Rule.SignedIn());
        })).ToList();

        Assert.Equal("scope open opens every row of 'smp_case' to everybody who passes signed-in.", Assert.Single(notes));
    }

    [Fact]
    public void A_method_that_is_meant_once_stops_the_start_when_it_is_called_twice()
    {
        static void Twice(string expected, Action<PortaqorBuilder> register, params (string, string?)[] settings) =>
            Assert.Contains($"{expected} is called twice.", TestModel.Create(register, null, settings).Problems);

        static ScopeBuilder Scope(PortaqorBuilder p) => p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());
        Twice("scope case: Allow", p => Scope(p).Allow(Rule.SignedIn()));
        Twice("scope case: OnRecord", p => Scope(p).OnRecord("smp_order"));
        Twice("scope keys: WithoutRecord", p => p.Scope("keys").WithoutRecord("a").WithoutRecord("b").Allow(Rule.SignedIn()));
        Twice("scope case: OnSites", p => Scope(p).OnSites("customers").OnSites("customers"));
        Twice("scope case: SharedWith", p => Scope(p).SharedWith().SharedWith());

        static ScheduleBuilder Nightly(PortaqorBuilder p) => p.Schedule("nightly", "0 3 * * *", "UTC").Starts("job", None.Value);
        Twice("schedule nightly: Starts", p => Nightly(p).Starts("other", None.Value));
        Twice("schedule nightly: MissedRuns", p => Nightly(p).MissedRuns(Missed.RunOnce).MissedRuns(Missed.Skip));
        Twice("schedule nightly: StartWithin", p => Nightly(p).StartWithin(TimeSpan.FromMinutes(2)).StartWithin(TimeSpan.FromMinutes(1)));
        Twice("schedule nightly: OnSites", p => Nightly(p).OnSites("customers").OnSites("customers"));

        (string, string?) key = ("Portaqor:Callers:erp:KeyHashes:0", "sha256:" + new string('a', 64));
        static EventBuilder<Approval> Event(PortaqorBuilder p, Action<CallerBuilder>? caller = null)
        {
            var erp = p.Caller("erp", CallerSignIn.ApiKey("x-key"));
            caller?.Invoke(erp);
            return erp.Event<Approval>("changed").EventIdHeader("x-id");
        }

        static void Handled(EventBuilder<Approval> added) => added.Handle((_, _, _) => Task.CompletedTask);
        Twice("caller erp: OnSites", p => Handled(Event(p, erp => erp.OnSites("customers").OnSites("customers"))), key);
        Twice("caller erp, event changed: EventId", p => Handled(Event(p).EventId(_ => "1").EventId(_ => "2")), key);
        Twice("caller erp, event changed: EventIdHeader", p => Handled(Event(p).EventIdHeader("x-other")), key);
        Twice("caller erp, event changed: Attempts", p => Handled(Event(p).Attempts(2).Attempts(3)), key);
        Twice("caller erp, event changed: TimeLimit", p => Handled(Event(p).TimeLimit(TimeSpan.FromMinutes(1)).TimeLimit(TimeSpan.FromMinutes(2))), key);
        Twice("caller erp, event changed: Logs", p => Handled(Event(p).Logs(_ => 1).Logs(_ => 2)), key);
        Twice("caller erp, event changed: Handle", p =>
        {
            var added = Event(p);
            Handled(added);
            Handled(added);
        }, key);

        static CatchUpBuilder CatchUp(PortaqorBuilder p, Action<CatchUpBuilder> add)
        {
            var catchUp = p.CatchUp("cases", "smp_case").Reads("smp_title").Every("0 3 * * *");
            add(catchUp);
            return catchUp;
        }

        static void Run(CatchUpBuilder catchUp) => catchUp.Handle((_, _, _) => Task.CompletedTask);
        Twice("catch-up cases: Every", p => Run(CatchUp(p, c => c.Every("0 4 * * *"))));
        Twice("catch-up cases: OnSites", p => Run(CatchUp(p, c => c.OnSites("customers").OnSites("customers"))));
        Twice("catch-up cases: Handle", p => Run(CatchUp(p, Run)));
    }

    private static void Simple(PortaqorBuilder p, string name, params string[] sites)
    {
        var added = p.Operation<None, None>(name).WithoutRecord("r").Allow(Rule.SignedIn());
        if (sites.Length > 0) added.OnSites(sites);
        added.Handle(Nothing);
    }

    private static OperationBuilder<RecordContext, CaseInput, None> Case(PortaqorBuilder p, Privilege privilege) =>
        p.Operation<CaseInput, None>("a").OnRecord("smp_case", input => input.CaseId, privilege).Allow(Rule.Baseline());

    private static Task<None> Nothing(PortaqorContext context, None input, CancellationToken cancellationToken) => Task.FromResult(None.Value);

    private static Task<None> NothingFor(PortaqorContext context, CaseInput input, CancellationToken cancellationToken) => Task.FromResult(None.Value);

    internal sealed record CaseInput(Guid CaseId, Guid? AccountId, string? Version);

    internal sealed record CaseResult(Guid CaseId);

    internal sealed record Approval(bool Ok);

    internal sealed record Open(object Anything);

    private sealed record ListStart(OperationBuilder<ListContext, None, None> Builder);

    private sealed class TestContextOf : RecordContext;

    internal sealed class Evaluator : IAccessEvaluator
    {
        public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) => Task.FromResult(AccessAnswer.Allow());
    }

    /// <summary>Conditions say nothing about the caller, and rules that read an input need the right one.</summary>
    [Fact]
    public void Conditions_and_new_rows_fit_their_registration()
    {
        var (condition, other) = (Rule.Where("smp_status = 1"), Rule.WhereRow<CaseInput>("smp_case", input => input.CaseId, "smp_status = 1"));
        void Record(PortaqorBuilder p, Rule rule) => p.Operation<CaseInput, None>("a").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(rule).Handle(NothingFor);
        void Without(PortaqorBuilder p, Rule rule) => p.Operation<None, None>("a").WithoutRecord("r").Allow(rule).Handle(Nothing);

        foreach (var rule in new[] { Rule.All(Rule.Baseline(), condition, other), Rule.All(Rule.Baseline(), Rule.Any(condition, Rule.Roles("Staff"))), Rule.Any(Rule.All(Rule.Baseline(), condition), Rule.Roles("Staff")), Rule.MayCreate("smp_task", "smp_caseid"), Rule.MayCreate<CaseInput>("smp_task", input => new { smp_caseid = input.CaseId }) })
            Assert.Empty(TestModel.Create(p => Record(p, rule)).Problems);
        foreach (var rule in new[] { condition, other, Rule.All(condition, other), Rule.Any(Rule.Baseline(), condition) })
            Assert.Contains("say nothing about the caller", TestModel.OneProblem(p => Record(p, rule)), StringComparison.Ordinal);

        Assert.Contains("is about a row that exists", TestModel.OneProblem(p => Without(p, Rule.All(Rule.SignedIn(), condition))), StringComparison.Ordinal);
        Assert.Contains("reads CaseInput, but the input is None", TestModel.OneProblem(p => Without(p, Rule.All(Rule.SignedIn(), other))), StringComparison.Ordinal);
        Assert.Contains("needs OnRecord", TestModel.OneProblem(p => Without(p, Rule.MayCreate("smp_task", "smp_caseid"))), StringComparison.Ordinal);
        Assert.Contains("this rule sees none", TestModel.OneProblem(p => p.Scope("s").OnRecord("smp_case").Allow(Rule.All(Rule.Baseline(), other))), StringComparison.Ordinal);
        Assert.Contains("Give the link a rule of its own", TestModel.OneProblem(p => p.Operation<CaseInput, None>("a").OnRecord("smp_case", input => input.CaseId, Privilege.Write)
            .Lookup("smp_accountid", "account").Allow(Rule.All(Rule.Baseline(), condition)).Handle(NothingFor)), StringComparison.Ordinal);
        Assert.Contains("'account; drop'", TestModel.OneProblem(p => Without(p, Rule.All(Rule.SignedIn(), Rule.MayCreate("account; drop")))), StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() => Rule.Where());
        Assert.Throws<ArgumentException>(() => Rule.Where("smp_status"));
        Assert.Throws<ArgumentException>(() => Rule.MayCreate("smp_task", "smp-case"));
    }

    [Fact]
    public void A_rule_for_the_start_is_asked_with_the_rule_of_the_job_and_only_then()
    {
        static void Job(PortaqorBuilder p, Rule? start)
        {
            var job = p.Job<CaseInput, None>("close").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Allow(Rule.Baseline());
            if (start is not null) job = job.AllowStart(start);
            job.Handle((_, _, _) => Task.FromResult(None.Value));
        }

        var with = TestModel.Create(p => Job(p, Rule.Where("smp_status = 1"))).Require().Registrations.Jobs["close"];
        Assert.Equal(("baseline", "all(baseline, where(smp_status = 1))"), (with.Data.Rule.ToString(), with.Start.Rule.ToString()));
        var without = TestModel.Create(p => Job(p, null)).Require().Registrations.Jobs["close"];
        Assert.Same(without.Data, without.Start);
        Assert.Contains("AllowStart", TestModel.OneProblem(p => Job(p, Rule.WhereRow<Approval>("smp_case", _ => Guid.Empty, "smp_status = 1"))), StringComparison.Ordinal);
        Assert.Contains("AllowStart", TestModel.OneProblem(p => p.Job<None, None>("close").WithoutRecord("r").Allow(Rule.Custom<Evaluator>()).AllowStart(Rule.Roles("Staff")).Public(Limits, _ => "x").StartableByPages()
            .Handle((_, _, _) => Task.FromResult(None.Value))), StringComparison.Ordinal);
    }
}
