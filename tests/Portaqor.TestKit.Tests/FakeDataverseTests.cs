using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Portaqor.TestKit.Tests;

/// <summary>Behaviour of <see cref="FakeDataverse"/> that Mirage does not have, has wrong, or that only a fake can produce.</summary>
public sealed class FakeDataverseTests : IAsyncLifetime
{
    private readonly FakeDataverse _d = new();
    private Guid _north, _south, _contact, _case;

    public async ValueTask InitializeAsync()
    {
        _d.Table("smp_Case", t => t.Text("smp_Number", 20).Choice("smp_Priority", (1, "Low"), (2, "High"))
            .Lookup("smp_AccountId", "account", "smp_account_smp_case").Lookup("smp_ContactId", "contact", "smp_contact_smp_case")
            .Key("smp_NumberKey", "smp_number").ChangeTracking().Notes(), name: "smp_Title");
        _north = _d.Add("account", new { name = "North" });
        _south = _d.Add("account", new { name = "South" });
        _contact = _d.Add("contact", new { firstname = "Ada", lastname = "Example", parentcustomerid = new Reference("account", _north) });
        _case = _d.Add("smp_case", new { smp_title = "First", smp_number = "C-1", smp_accountid = _north, smp_contactid = _contact });
        _d.Add("smp_case", new { smp_title = "Second", smp_number = "C-2", smp_accountid = _south });
        await _d.StartAsync();
        _d.Requests.Clear();
    }

    public ValueTask DisposeAsync() => _d.DisposeAsync();

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {text}");
        return JsonNode.Parse(text)!;
    }

    private static async Task<string> CodeAsync(HttpResponseMessage response) => (string)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!["code"]!;

    private static async Task<string[]> NumbersAsync(HttpClient client, Guid? caller = null, string path = "smp_cases?$select=smp_number&$orderby=smp_number")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (caller is { } id) request.Headers.Add("MSCRMCallerID", id.ToString());
        using var response = await client.SendAsync(request);
        return [.. (await ReadAsync(response))["value"]!.AsArray().Select(row => (string)row!["smp_number"]!)];
    }

    private static HttpRequestMessage Batch(string? outerCaller, params (string Path, string? Caller)[] parts)
    {
        var text = string.Concat(parts.Select(p =>
            $"--b\r\nContent-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n\r\nGET {p.Path} HTTP/1.1\r\n{(p.Caller is null ? "" : $"MSCRMCallerID: {p.Caller}\r\n")}\r\n\r\n")) + "--b--\r\n";
        var request = new HttpRequestMessage(HttpMethod.Post, "$batch") { Content = new StringContent(text, Encoding.UTF8) };
        request.Content.Headers.ContentType = new("multipart/mixed") { Parameters = { new("boundary", "b") } };
        if (outerCaller is not null) request.Headers.Add("MSCRMCallerID", outerCaller);
        return request;
    }

    // ------------------------------------------------------------------------------------------------ who acts

    [Fact]
    public async Task A_caller_on_the_batch_does_not_count_for_its_parts()
    {
        // Microsoft documents this. Mirage applies the outer header, so the comparison cannot cover it.
        var nobody = _d.User("Without rights", Guid.NewGuid());
        using var client = _d.Client();
        using var request = Batch(nobody.ToString(), ("/api/data/v9.2/WhoAmI", null), ("WhoAmI", nobody.ToString()), ("WhoAmI", Guid.NewGuid().ToString()), ("WhoAmI", ""));
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var application = _d.Applications[0].UserId;
        Assert.Equal([application, nobody, application, application], _d.Requests.All.Single().Parts.Select(p => p.ActingUser));
        Assert.Contains(nobody.ToString(), text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_caller_runs_with_all_rights_of_the_application()
    {
        using var client = _d.Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, "WhoAmI");
        request.Headers.TryAddWithoutValidation("MSCRMCallerID", "");
        Assert.Equal(_d.Applications[0].UserId, (Guid)(await ReadAsync(await client.SendAsync(request)))["UserId"]!);
    }

    [Fact]
    public async Task Acting_for_a_user_needs_the_rights_of_both()
    {
        var reader = _d.AddRole("Case reader").Grant(Rights.Read, "smp_case");
        var acting = _d.AddRole("Acting").Grant("prvActOnBehalfOfAnotherUser");
        var user = _d.User("Reader", Guid.NewGuid(), reader);
        _d.Application("blind", acting);
        _d.Application("seeing", acting, reader);
        using var blind = _d.Client("blind");
        using var seeing = _d.Client("seeing");

        Assert.Equal(["C-1", "C-2"], await NumbersAsync(seeing, user));
        using var request = new HttpRequestMessage(HttpMethod.Get, "smp_cases") { Headers = { { "MSCRMCallerID", user.ToString() } } };
        using var refused = await blind.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("0x80040220", await CodeAsync(refused));
    }

    // ------------------------------------------------------------------------------------------------ faults of the real service

    /// <summary>The real service was seen to do this. Mirage gives the right rows, so the comparison cannot cover it.</summary>
    [Theory]
    [InlineData("<filter type='or'>{H}{H2}</filter>", "South,West")]
    [InlineData("<filter type='or'>{H}{P}</filter>", "")]
    [InlineData("<filter type='or'>{H}{H2}{P}</filter>", "North,South,West")]
    [InlineData("<filter>{H}{P}</filter>", "")]
    [InlineData("<filter><filter type='or'>{H}<condition attribute='name' operator='eq' value='North'/></filter>{P}</filter>", "North")]
    [InlineData("<filter>{inside:H}</filter>", null)]
    [InlineData("<filter>{inside:or(H,H2)}</filter>", "West")]
    public async Task A_hierarchy_beside_or_inside_a_join_goes_wrong_as_in_the_real_service(string filter, string? names)
    {
        _d.Add("account", new { name = "West", parentaccountid = _south });
        string Under(Guid id) => $"<condition attribute='accountid' operator='eq-or-under' value='{id:D}'/>";
        var (h, h2) = (Under(_south), Under(Guid.NewGuid()));
        string Inside(string inner) => $"<link-entity name='account' from='accountid' to='parentaccountid' link-type='any'>{inner}</link-entity>";
        filter = filter.Replace("{inside:H}", Inside($"<filter>{h}</filter>"), StringComparison.Ordinal)
            .Replace("{inside:or(H,H2)}", Inside($"<filter type='or'>{h}{h2}</filter>"), StringComparison.Ordinal)
            .Replace("{P}", "<link-entity name='contact' from='parentcustomerid' to='accountid' link-type='any'/>", StringComparison.Ordinal)
            .Replace("{H}", h, StringComparison.Ordinal).Replace("{H2}", h2, StringComparison.Ordinal);
        using var client = _d.Client();
        using var response = await client.GetAsync($"accounts?fetchXml={Uri.EscapeDataString($"<fetch><entity name='account'><attribute name='name'/>{filter}<order attribute='name'/></entity></fetch>")}");

        if (names is null)
        {
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Equal("0x80044150", await CodeAsync(response));
            return;
        }

        Assert.Equal(names, string.Join(',', (await ReadAsync(response))["value"]!.AsArray().Select(row => (string)row!["name"]!)));
    }

    [Fact]
    public async Task A_table_can_lack_the_bulk_messages()
    {
        _d.Table("smp_Old", t => t.WithoutBulkMessages(), name: "smp_Name");
        using var client = _d.Client();
        using var response = await client.PostAsJsonAsync(
            "smp_olds/Microsoft.Dynamics.CRM.CreateMultiple", new { Targets = new[] { new Dictionary<string, string> { ["@odata.type"] = "Microsoft.Dynamics.CRM.smp_old" } } });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ------------------------------------------------------------------------------------------------ sites

    [Fact]
    public async Task A_site_setting_is_a_row_or_a_component()
    {
        var (standard, enhanced) = (_d.Site("first", DataModel.Standard), _d.Site("second", DataModel.Enhanced));
        standard.Setting("KnowledgeManagement/NotesFilter", "*A*");
        enhanced.Setting("KnowledgeManagement/NotesFilter", "*B*", active: false, fromVariable: true);
        using var client = _d.Client();

        var row = (await ReadAsync(await client.GetAsync($"adx_sitesettings?$select=adx_name,adx_value,adx_source,statecode&$filter=_adx_websiteid_value eq {standard.WebsiteId}")))["value"]!.AsArray().Single()!;
        var component = (await ReadAsync(await client.GetAsync(
            $"powerpagecomponents?$select=name,content,statecode&$filter=_powerpagesiteid_value eq {enhanced.WebsiteId} and powerpagecomponenttype eq 9")))["value"]!.AsArray().Single()!;

        Assert.Equal(("KnowledgeManagement/NotesFilter", "*A*", 0, 0), ((string)row["adx_name"]!, (string)row["adx_value"]!, (int)row["adx_source"]!, (int)row["statecode"]!));
        Assert.Equal(("KnowledgeManagement/NotesFilter", 1), ((string)component["name"]!, (int)component["statecode"]!));
        var content = JsonNode.Parse((string)component["content"]!)!;
        Assert.Equal(("*B*", 1), ((string)content["value"]!, (int)content["source"]!));
    }

    [Theory]
    [InlineData(DataModel.Standard)]
    [InlineData(DataModel.Enhanced)]
    public void The_oracle_follows_roles_scopes_and_parents(DataModel model)
    {
        var site = _d.Site("Portal", model);
        var manager = site.Role("Manager");
        var other = site.Role("Other");
        var account = site.Permission("Account", "account", Scope.Account, Rights.Read, [manager], "account_parent_account");
        site.Permission("Own", "smp_case", Scope.Contact, Rights.Read | Rights.Write, [site.AuthenticatedUsers], "smp_contact_smp_case");
        site.Permission("All", "smp_case", Scope.Global, Rights.Read, [manager]);
        var below = site.Permission("Below", "smp_case", Scope.Parent, Rights.Delete, [manager], "smp_account_smp_case", account);
        var child = _d.Add("account", new { name = "Child", parentaccountid = _north });
        var deep = _d.Add("smp_case", new { smp_number = "C-3", smp_accountid = child });

        Assert.Equal([_case], site.Allowed(_contact, Rights.Read, "smp_case"));
        site.Assign(_contact, manager);
        Assert.Equal(3, site.Allowed(_contact, Rights.Read, "smp_case").Count);
        Assert.Equal([_case], site.Allowed(_contact, Rights.Write, "smp_case"));
        Assert.Equal([deep], site.Allowed(_contact, Rights.Delete, "smp_case"));

        // A parent needs no Read. Every level must be active.
        site.SetRights(account, Rights.Append);
        Assert.Equal([deep], site.Allowed(_contact, Rights.Delete, "smp_case"));
        Assert.Empty(site.Allowed(_contact, Rights.Read, "account"));
        site.SetRights(account, Rights.Read);
        site.SetActive(below, false);
        Assert.Empty(site.Allowed(_contact, Rights.Delete, "smp_case"));
        site.SetActive(below, true);
        site.SetActive(manager, false);
        Assert.Equal([_case], site.Allowed(_contact, Rights.Read, "smp_case"));
        site.SetActive(manager, true);
        site.Unassign(_contact, manager).Assign(_contact, other);
        Assert.Equal([_case], site.Allowed(_contact, Rights.Read, "smp_case"));
        _d.Update("contact", _contact, new { statecode = 1 });
        Assert.Empty(site.Allowed(_contact, Rights.Read, "smp_case"));
    }

    [Theory]
    [InlineData(DataModel.Standard)]
    [InlineData(DataModel.Enhanced)]
    public void Child_roles_neither_restrict_nor_grant_access_to_the_oracle(DataModel model)
    {
        var site = _d.Site("Portal", model);
        var (manager, other) = (site.Role("Manager"), site.Role("Other"));
        site.Assign(_contact, manager);
        var top = site.Permission("Contacts", "contact", Scope.Self, Rights.Read, [manager]);
        site.Permission("Without roles", "smp_case", Scope.Parent, Rights.Read, [], "smp_contact_smp_case", top);
        site.Permission("With another role", "smp_case", Scope.Parent, Rights.Write, [other], "smp_contact_smp_case", top);
        var open = site.Permission("Nobody", "contact", Scope.Self, Rights.Read, []);
        site.Permission("Below nobody", "smp_case", Scope.Parent, Rights.Delete, [manager], "smp_contact_smp_case", open);

        Assert.Equal([_case], site.Allowed(_contact, Rights.Read, "smp_case"));
        Assert.Equal([_case], site.Allowed(_contact, Rights.Write, "smp_case"));
        Assert.Empty(site.Allowed(_contact, Rights.Delete, "smp_case"));
        site.Assign(_contact, other);
        Assert.Equal([_case], site.Allowed(_contact, Rights.Write, "smp_case"));
        site.Unassign(_contact, manager);
        Assert.Empty(site.Allowed(_contact, Rights.Write, "smp_case"));
    }

    [Fact]
    public void Generated_filters_use_the_root_roles_for_every_descendant()
    {
        var site = _d.Site("Portal", DataModel.Enhanced, enhancedAuthorization: 3);
        var (manager, other) = (site.Role("Manager"), site.Role("Other"));
        var user = site.MapUser(_contact);
        var root = site.Permission("Contacts", "contact", Scope.Self, Rights.Read, [manager]);
        site.Permission("Cases", "smp_case", Scope.Parent, Rights.Write, [other], "smp_contact_smp_case", root);
        site.Assign(_contact, manager);
        Assert.Equal([_case], site.SelectedByStoredFilters(user, Rights.Write, "smp_case"));
        site.Unassign(_contact, manager).Assign(_contact, other);
        Assert.Empty(site.SelectedByStoredFilters(user, Rights.Write, "smp_case"));
    }

    [Fact]
    public async Task Both_data_models_have_the_shape_of_a_real_site()
    {
        var standard = _d.Site("Standard", DataModel.Standard);
        var enhanced = _d.Site("Enhanced", DataModel.Enhanced, enhancedAuthorization: 3);
        foreach (var site in new[] { standard, enhanced })
        {
            var role = site.Role("Manager");
            site.Assign(_contact, role);
            var parent = site.Permission("Accounts", "account", Scope.Account, Rights.Read, [role], "account_parent_account");
            site.Permission("Cases", "smp_case", Scope.Parent, Rights.Read, [role], "smp_account_smp_case", parent);
        }
        using var client = _d.Client();

        var row = (await ReadAsync(await client.GetAsync("adx_entitypermissions?$select=adx_entitylogicalname,adx_scope,adx_read,adx_write,adx_parentrelationship,_adx_websiteid_value,_adx_parententitypermission_value&$filter=adx_entityname eq 'Cases'")))["value"]![0]!;
        Assert.Equal((756150003, true, false, standard.WebsiteId), ((int)row["adx_scope"]!, (bool)row["adx_read"]!, (bool)row["adx_write"]!, (Guid)row["_adx_websiteid_value"]!));
        Assert.NotNull(row["_adx_parententitypermission_value"]);

        var component = (await ReadAsync(await client.GetAsync("powerpagecomponents?$select=content,powerpagecomponenttype,_powerpagesiteid_value&$filter=name eq 'Cases'")))["value"]![0]!;
        Assert.Equal((18, enhanced.WebsiteId), ((int)component["powerpagecomponenttype"]!, (Guid)component["_powerpagesiteid_value"]!));
        var content = JsonNode.Parse((string)component["content"]!)!;
        Assert.Equal(("smp_case", 756150003, "smp_account_smp_case", true),
            ((string)content["entitylogicalname"]!, (int)content["scope"]!, (string)content["parentrelationship"]!, (bool)content["read"]!));
        Assert.Single(content["adx_entitypermission_webrole"]!.AsArray());

        Assert.Single((await ReadAsync(await client.GetAsync("adx_webrole_contactset?$select=contactid")))["value"]!.AsArray());
        Assert.Single((await ReadAsync(await client.GetAsync("powerpagecomponent_mspp_webrole_contactset?$select=contactid")))["value"]!.AsArray());
    }

    /// <summary>As seen in Dataverse: the user of a contact holds generated security roles, and only a caller with both privileges acts as it.</summary>
    [Fact]
    public async Task A_mapped_user_holds_generated_record_filters_and_only_a_portal_application_acts_as_it()
    {
        var site = _d.Site("Suppliers", DataModel.Enhanced, enhancedAuthorization: 3);
        var viewer = site.Role("Viewer");
        site.Permission("Own", "smp_case", Scope.Contact, Rights.Read, [site.AuthenticatedUsers], "smp_contact_smp_case");
        site.Permission("Of the account", "smp_case", Scope.Account, Rights.Read, [viewer], "smp_account_smp_case");
        var colleague = _d.Add("contact", new { lastname = "Colleague", parentcustomerid = new Reference("account", _north) });
        var user = site.MapUser(colleague);
        using var client = _d.Client();

        Assert.Empty(site.SelectedByStoredFilters(user, Rights.Read, "smp_case"));
        site.Assign(colleague, viewer);
        Assert.Equal([_case], site.SelectedByStoredFilters(user, Rights.Read, "smp_case"));
        Assert.Contains("eq-userid", _d.Find("recordfilter", site.RecordFilterOf(viewer, Rights.Read, "smp_case"))!["fetchxml"] as string, StringComparison.Ordinal);

        var privileges = (await ReadAsync(await client.GetAsync($"RetrieveRolePrivilegesRole(RoleId={site.SecurityRoleOf(viewer)})")))["RolePrivileges"]!.AsArray();
        // The role also reads the own contact and the own account, as every generated role does without a table permission.
        Assert.Equal(3, privileges.Count);
        Assert.All(privileges, privilege => Assert.Equal("RecordFilter", (string)privilege!["Depth"]!));
        Assert.Contains(site.RecordFilterOf(viewer, Rights.Read, "smp_case"), privileges.Select(privilege => (Guid)privilege!["RecordFilterId"]!));

        var reads = _d.AddRole("Cases").Grant(Rights.Read, "smp_case");
        _d.Application("delegate", reads, _d.AddRole("Delegate").Grant("prvActOnBehalfOfAnotherUser"));
        _d.Application("portal", reads, _d.AddRole("Act for contacts").GrantActForContacts());
        using var without = _d.Client("delegate");
        using var request = new HttpRequestMessage(HttpMethod.Get, "smp_cases") { Headers = { { "MSCRMCallerID", user.ToString() } } };
        using var refused = await without.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal((HttpStatusCode.Forbidden, "0x8004d24b"), (refused.StatusCode, await CodeAsync(refused)));
        using var portal = _d.Client("portal");
        Assert.Equal(["C-1"], await NumbersAsync(portal, user));
    }

    [Fact]
    public async Task Staff_roles_count_directly_and_through_a_team()
    {
        var (direct, team) = (_d.AddRole("Direct"), _d.AddRole("Through a team"));
        var objectId = Guid.NewGuid();
        var user = _d.User("Staff", objectId, direct);
        _d.Team("Administrators", [user], team);
        using var client = _d.Client();

        var roles = (await ReadAsync(await client.GetAsync($"RetrieveAadUserRoles(DirectoryObjectId={objectId})?$select=roleid")))["value"]!.AsArray();
        Assert.Equal(new[] { direct.Id, team.Id }.Order(), roles.Select(r => (Guid)r!["roleid"]!).Order());
        // As in Dataverse: a directory object that it cannot find is an error.
        using var unknown = await client.GetAsync($"RetrieveAadUserRoles(DirectoryObjectId={Guid.NewGuid()})");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains("0x80041d28", await unknown.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("top='2'", "First")]
    [InlineData("count='2' page='2'", "Order 0001")]
    [InlineData("count='2' page='3' paging-cookie='&lt;cookie&gt;&lt;smp_title last=&quot;Order 0499&quot;/&gt;&lt;smp_caseid last=&quot;ffffffff-ffff-ffff-ffff-ffffffffffff&quot;/&gt;&lt;/cookie&gt;'", "Order 0500")]
    public void A_small_fetch_page_does_not_render_every_matching_row(string paging, string first)
    {
        for (var i = 0; i < 1000; i++) _d.Add("smp_case", new { smp_title = $"Order {i:D4}", smp_priority = 1, smp_accountid = _north });
        var principal = new Principal(_d, _d.SystemUserId, null);
        var preferences = new Preferences("odata.include-annotations=\"*\"");
        lock (_d.Store.Gate)
        {
            var query = new Testing.FetchXml(_d, principal, _d.Tables["smp_case"],
                $"<fetch {paging} returntotalrecordcount='true'><entity name='smp_case'><order attribute='smp_title'/></entity></fetch>");
            query.Run(preferences);

            var before = GC.GetAllocatedBytesForCurrentThread();
            var page = query.Run(preferences);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal(1002, (int)page["@odata.count"]!);
            Assert.Equal(2, page["value"]!.AsArray().Count);
            Assert.Equal(first, (string?)page["value"]![0]!["smp_title"]);
            Assert.True(bytes < 1024 * 1024, $"Fetching two rows allocated {bytes} bytes.");
        }
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, int.MaxValue)]
    public async Task A_large_page_number_cannot_wrap_back_to_the_start(bool distinct, int count)
    {
        _d.Limits.PageSize = int.MaxValue;
        using var client = _d.Client();
        var fetch = $"<fetch page='{int.MaxValue}' count='{count}' distinct='{(distinct ? 1 : 0)}' returntotalrecordcount='true'><entity name='smp_case'><attribute name='smp_title'/></entity></fetch>";
        using var response = await client.GetAsync($"smp_cases?fetchXml={Uri.EscapeDataString(fetch)}");
        var page = await ReadAsync(response);
        Assert.Equal(2, (int)page["@odata.count"]!);
        Assert.Empty(page["value"]!.AsArray());
        Assert.Null(page["@Microsoft.Dynamics.CRM.fetchxmlpagingcookie"]);
    }

    [Fact]
    public async Task A_descending_fetch_cookie_keeps_tied_rows_and_distinct_pages_count_projected_values()
    {
        _d.Add("smp_case", new { smp_title = "First" });
        _d.Add("smp_case", new { smp_title = "Third" });
        using var client = _d.Client();
        var titles = new List<string>();
        var ids = new HashSet<Guid>();
        var paging = "";
        for (var i = 0; i < 4; i++)
        {
            var page = await PageAsync(i == 0 ? paging : $"page='{int.MaxValue}' {paging}");
            var row = Assert.Single(page["value"]!.AsArray())!;
            Assert.True(ids.Add((Guid)row["smp_caseid"]!));
            titles.Add((string)row["smp_title"]!);
            var cookie = (string?)page["@Microsoft.Dynamics.CRM.fetchxmlpagingcookie"];
            if (cookie is null) break;
            var envelope = System.Xml.Linq.XElement.Parse(cookie);
            Assert.Equal(i == 0 ? 2 : int.MaxValue, (int)envelope.Attribute("pagenumber")!);
            var encoded = envelope.Attribute("pagingcookie")!.Value;
            var inner = Uri.UnescapeDataString(Uri.UnescapeDataString(encoded));
            paging = $"paging-cookie='{System.Security.SecurityElement.Escape(inner)}'";
        }

        Assert.Equal(["Third", "Second", "First", "First"], titles);
        var projected = new List<string>();
        for (var i = 1; i <= 3; i++)
        {
            // Distinct pages use offsets, even when a caller sends a cookie from a different query.
            var distinct = await PageAsync($"distinct='true' page='{i}' {paging}");
            Assert.Equal(3, (int)distinct["@odata.count"]!);
            Assert.Null(distinct["@Microsoft.Dynamics.CRM.fetchxmlpagingcookie"]);
            projected.Add((string)Assert.Single(distinct["value"]!.AsArray())!["smp_title"]!);
        }

        Assert.Equal(["Third", "Second", "First"], projected);

        async Task<JsonNode> PageAsync(string options)
        {
            var fetch = $"<fetch count='1' returntotalrecordcount='true' {options}><entity name='smp_case'><attribute name='smp_title'/><order attribute='smp_title' descending='true'/></entity></fetch>";
            using var response = await client.GetAsync($"smp_cases?fetchXml={Uri.EscapeDataString(fetch)}");
            return await ReadAsync(response);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void One_table_definition_does_not_build_unrelated_metadata(bool byId)
    {
        for (var i = 0; i < 100; i++) _d.Table($"smp_Other{i}", table => table.Text("smp_Info"));
        const string Name = "smp_other99";
        var key = byId ? _d.Tables[Name].MetadataId.ToString("D") : $"LogicalName='{Name}'";
        var principal = new Principal(_d, _d.SystemUserId, null);
        var request = new ApiRequest("GET", $"EntityDefinitions({key})?$select=LogicalName", new Dictionary<string, string>(), "", principal);
        ApiResponse result;
        long bytes;
        lock (_d.Store.Gate)
        {
            _d.Engine.Execute(request);
            var before = GC.GetAllocatedBytesForCurrentThread();
            result = _d.Engine.Execute(request);
            bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.Equal(Name, (string?)JsonNode.Parse(result.Body!)!["LogicalName"]);
        Assert.True(bytes < 512 * 1024, $"Reading one table allocated {bytes} bytes.");
    }

    [Fact]
    public async Task Keyed_metadata_keeps_the_selected_table_and_cast()
    {
        using var client = _d.Client();
        var table = $"EntityDefinitions({_d.Tables["smp_case"].MetadataId:D})";
        const string Lookup = "Microsoft.Dynamics.CRM.LookupAttributeMetadata";
        using var found = await client.GetAsync($"{table}/Attributes(LogicalName='smp_accountid')/{Lookup}?$select=LogicalName,Targets");
        var column = await ReadAsync(found);
        Assert.Equal("smp_accountid", (string?)column["LogicalName"]);
        Assert.Equal("account", (string?)column["Targets"]![0]);
        using var absent = await client.GetAsync($"{table}/Attributes(LogicalName='smp_missing')");
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        Assert.Equal("0x80060888", await CodeAsync(absent));
    }

    /// <summary>Observed in Dataverse: table definitions need a privilege for tables, columns, relationships and keys each.</summary>
    [Theory]
    [InlineData("prvReadEntity")]
    [InlineData("prvReadAttribute")]
    [InlineData("prvReadRelationship")]
    [InlineData("prvReadAsyncOperation")]
    public async Task Table_definitions_need_their_privileges(string missing)
    {
        const string Address = "EntityDefinitions(LogicalName='smp_case')?$select=LogicalName&$expand=Attributes($select=LogicalName),Keys($select=SchemaName),ManyToOneRelationships($select=SchemaName)";
        var role = _d.AddRole("Definitions").Grant("prvReadEntity", "prvReadAttribute", "prvReadRelationship", "prvReadAsyncOperation");
        _d.Application("definitions", role);
        using var client = _d.Client("definitions");
        await ReadAsync(await client.GetAsync(Address));

        role.Revoke(missing);
        using var refused = await client.GetAsync(Address);

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains(missing, await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    /// <summary>Observed in Dataverse: with change tracking first, annotations after the page size make the header invalid.</summary>
    [Theory]
    [InlineData("odata.include-annotations=\"*\",odata.track-changes,odata.maxpagesize=5", HttpStatusCode.OK)]
    [InlineData("odata.track-changes,odata.maxpagesize=5,odata.include-annotations=\"*\"", HttpStatusCode.BadRequest)]
    public async Task The_order_of_preferences_of_change_tracking(string prefer, HttpStatusCode expected)
    {
        using var client = _d.Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, "smp_cases?$select=smp_number");
        request.Headers.TryAddWithoutValidation("Prefer", prefer);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Access_to_a_row_is_the_sum_of_roles()
    {
        var user = _d.User("Staff", Guid.NewGuid(), _d.AddRole("Reader").Grant(Rights.Read | Rights.Append, "smp_case"));
        using var client = _d.Client();
        var target = Uri.EscapeDataString($$"""{"@odata.id":"smp_cases({{_case}})"}""");
        var answer = await ReadAsync(await client.GetAsync($"systemusers({user})/Microsoft.Dynamics.CRM.RetrievePrincipalAccess(Target=@t)?@t={target}"));
        Assert.Equal("ReadAccess, AppendAccess", (string?)answer["AccessRights"]);

        var privileges = (await ReadAsync(await client.GetAsync($"systemusers({user})/Microsoft.Dynamics.CRM.RetrieveUserPrivileges()")))["RolePrivileges"]!.AsArray();
        Assert.Equal(["prvReadsmp_Case", "prvAppendsmp_Case"], privileges.Select(p => (string?)p!["PrivilegeName"]).OrderDescending(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_managed_identity_address_gives_a_token()
    {
        using var client = new HttpClient();
        var query = $"?api-version=2018-02-01&resource={Uri.EscapeDataString(_d.Url.ToString())}&client_id={_d.Applications[0].ClientId}";
        using var without = await client.GetAsync($"{_d.ManagedIdentity}{query}");
        Assert.Equal(HttpStatusCode.BadRequest, without.StatusCode);
        client.DefaultRequestHeaders.Add("Metadata", "true");
        client.DefaultRequestHeaders.Authorization = new("Bearer", (string?)(await ReadAsync(await client.GetAsync($"{_d.ManagedIdentity}{query}")))["access_token"]);
        Assert.Equal(_d.OrganizationId, (Guid)(await ReadAsync(await client.GetAsync(new Uri(_d.Api, "WhoAmI"))))["OrganizationId"]!);
        _d.RevokeTokens();
        using var expired = await client.GetAsync(new Uri(_d.Api, "WhoAmI"));
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
    }

    // ------------------------------------------------------------------------------------------------ lookups and enhanced authorization

    [Fact]
    public void Lookup_order_matches_the_table_after_deleting_and_inserting_rows()
    {
        var table = _d.Tables["smp_case"];
        _d.Add("smp_case", new { smp_title = "Third", smp_number = "C-3", smp_accountid = _north });
        _d.Delete("smp_case", _case);
        lock (_d.Store.Gate)
        {
            Assert.Single(_d.Store.Where(table, "smp_accountid", _north));
            _d.Add("smp_case", new { smp_title = "Fourth", smp_number = "C-4", smp_accountid = _north });
            Assert.Equal(_d.Store.All(table.Name).Where(row => row.LookupId("smp_accountid") == _north),
                _d.Store.Where(table, "smp_accountid", _north));
        }
    }

    [Fact]
    public void Generated_privileges_track_role_changes_and_ignore_rolled_back_links()
    {
        var site = _d.Site("shop", DataModel.Enhanced, enhancedAuthorization: 3);
        var reader = site.Role("Reader");
        var editor = site.Role("Editor");
        site.Permission("Read", "smp_case", Scope.Global, Rights.Read, [reader, editor]);
        site.Permission("Edit", "smp_case", Scope.Global, Rights.Write, [editor]);
        var person = _d.Contact("Ada", "Reader");
        var user = Assert.Single(_d.Rows("powerpagesusermapping")).LookupId("systemuser")!.Value;
        Assert.Contains(_case, site.SelectedByStoredFilters(user, Rights.Read, "smp_case"));
        Assert.Empty(site.SelectedByStoredFilters(user, Rights.Write, "smp_case"));
        lock (_d.Store.Gate)
        {
            _d.Store.Atomic(() =>
            {
                site.Assign(person, editor);
                return false;
            }, keep => keep);
        }
        Assert.Empty(site.SelectedByStoredFilters(user, Rights.Write, "smp_case"));
        site.Assign(person, editor, editor);
        Assert.Contains(_case, site.SelectedByStoredFilters(user, Rights.Write, "smp_case"));
        site.Unassign(person, editor);
        Assert.Empty(site.SelectedByStoredFilters(user, Rights.Write, "smp_case"));
        Assert.Contains(_case, site.SelectedByStoredFilters(user, Rights.Read, "smp_case"));
    }

    [Fact]
    public void The_contact_helper_maps_only_sites_with_enhanced_authorization()
    {
        _d.Site("standard", DataModel.Standard);
        _d.Site("enhanced", DataModel.Enhanced);
        var first = _d.Site("one", DataModel.Enhanced, enhancedAuthorization: 3);
        var second = _d.Site("two", DataModel.Enhanced, enhancedAuthorization: 3);
        var person = _d.Contact("Ada");
        var mappings = _d.Rows("powerpagesusermapping");
        Assert.Equal([first.WebsiteId, second.WebsiteId], mappings.Select(mapping => mapping.LookupId("siteid")));
        Assert.All(mappings, mapping => Assert.Equal(person, mapping.LookupId("contact")));
        Assert.Equal(2, mappings.Select(mapping => mapping.LookupId("systemuser")).Distinct().Count());
        _d.Add("contact", new { lastname = "Unmapped" });
        Assert.Equal(2, _d.Rows("powerpagesusermapping").Count);
    }

    // ------------------------------------------------------------------------------------------------ log and faults

    [Fact]
    public async Task Keeping_only_selected_requests_does_not_change_their_execution_or_total()
    {
        using var client = _d.Client();
        _d.Requests.Capture = new() { Limit = 1, Include = request => request.Table == "WhoAmI" };
        var total = await _d.Requests.CountDuringAsync(async () =>
        {
            using var first = await client.GetAsync("WhoAmI");
            using var second = await client.GetAsync("WhoAmI");
            Assert.Equal(["C-1", "C-2"], await NumbersAsync(client));
        });
        Assert.Equal(3, total);
        Assert.Equal(2, Assert.Single(_d.Requests.All).Number);
        _d.Requests.Capture = new() { Limit = 0 };
        using var last = await client.GetAsync("WhoAmI");
        Assert.Equal(HttpStatusCode.OK, last.StatusCode);
        Assert.Empty(_d.Requests.Take());
    }

    [Fact]
    public async Task Custom_set_names_added_after_start_reach_the_right_table_and_log()
    {
        using var client = _d.Client();
        using var missing = await client.GetAsync("smp_people");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        _d.Table("smp_Person", _ => { }, set: "smp_people");
        _d.ManyToMany("smp_Case_Person", "smp_case", "smp_person", set: "smp_links");
        using var people = await client.GetAsync("smp_people");
        using var links = await client.GetAsync("smp_links");
        Assert.Equal(HttpStatusCode.OK, people.StatusCode);
        Assert.Equal(HttpStatusCode.OK, links.StatusCode);
        Assert.Equal(["smp_people", "smp_person", "smp_case_person"], _d.Requests.Operations.Select(request => request.Table));
    }

    [Fact]
    public async Task Requests_are_counted_and_kept_without_the_token()
    {
        using var client = _d.Client();
        Assert.Equal(1, await _d.Requests.CountDuringAsync(() => NumbersAsync(client)));
        using var batch = Batch(null, ("smp_cases?$select=smp_number", null), ("accounts?$top=1", null));
        (await client.SendAsync(batch)).Dispose();

        Assert.Equal(2, _d.Requests.Count);
        Assert.Equal(["smp_case", "smp_case", "account"], _d.Requests.Operations.Select(r => r.Table));
        Assert.Equal(2, _d.Requests.For("smp_case").Count);
        Assert.DoesNotContain(_d.Requests.Writes, r => r.Table != "$batch");
        Assert.Empty(_d.Requests.Writes);
        Assert.All(_d.Requests.All, r => Assert.DoesNotContain("Authorization", r.Headers.Keys, StringComparer.OrdinalIgnoreCase));
        Assert.All(_d.Requests.All, r => Assert.Equal(("app", 200), (r.Caller, r.Status)));
        var operations = _d.Requests.Operations;
        var taken = _d.Requests.Take();
        await Task.WhenAll(taken.Select(request => request.Finished)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(operations, operation => Assert.True(operation.Finished.IsCompletedSuccessfully));
        Assert.Empty(_d.Requests.Operations);
        Assert.Equal([taken[0], .. taken[1].Parts], operations);
    }

    [Fact]
    public async Task Answers_fail_as_planned()
    {
        using var client = _d.Client();
        _d.Faults.Next(Fault.Throttled(TimeSpan.FromSeconds(7))).Next(Fault.Unavailable(TimeSpan.FromSeconds(9), asDate: true)).Next(Fault.VersionConflict()).Next(Fault.Raw(502, "<html>"));
        using var throttled = await client.GetAsync("WhoAmI");
        Assert.Equal((429, "0x80072322", 7), ((int)throttled.StatusCode, await CodeAsync(throttled), (int)throttled.Headers.RetryAfter!.Delta!.Value.TotalSeconds));
        using var unavailable = await client.GetAsync("WhoAmI");
        Assert.Equal(503, (int)unavailable.StatusCode);
        Assert.InRange((unavailable.Headers.RetryAfter!.Date!.Value - DateTimeOffset.UtcNow).TotalSeconds, 5, 10);
        using var conflict = await client.GetAsync("WhoAmI");
        Assert.Equal((412, "0x80060882"), ((int)conflict.StatusCode, await CodeAsync(conflict)));
        using var gateway = await client.GetAsync("WhoAmI");
        Assert.Equal((502, "text/html"), ((int)gateway.StatusCode, gateway.Content.Headers.ContentType!.MediaType));
        using var normal = await client.GetAsync("WhoAmI");
        Assert.Equal(200, (int)normal.StatusCode);

        _d.Faults.On("smp_case", Fault.BrokenJson(), 1);
        using var other = await client.GetAsync("accounts?$select=name");
        await ReadAsync(other);
        using var broken = await client.GetAsync("smp_cases?$select=smp_number");
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => ReadAsync(broken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_connection_ends_before_or_after_the_effect(bool after)
    {
        using var client = _d.Client();
        // The client of .NET repeats a request itself when a pooled connection breaks at once, so it gets a fresh one.
        client.DefaultRequestHeaders.ConnectionClose = true;
        _d.Faults.Add(after ? Fault.DropAfterwards() : Fault.DropBefore(), r => r.Method == "POST");
        await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsJsonAsync("smp_cases", new { smp_title = "Lost", smp_number = "L-1" }));
        Assert.Equal(after ? 1 : 0, _d.Rows("smp_case").Count(r => Equals(r["smp_number"], "L-1")));
        Assert.Equal(0, _d.Requests.All.Single().Status);
    }

    [Fact]
    public async Task A_batch_can_answer_too_little_or_in_the_wrong_order()
    {
        using var client = _d.Client();
        async Task<string> SendAsync()
        {
            using var request = Batch(null, ("WhoAmI", null), ("smp_nothings", null), ("accounts?$top=1", null));
            request.Headers.Add("Prefer", "odata.continue-on-error");
            using var response = await client.SendAsync(request);
            return string.Join(' ', (await response.Content.ReadAsStringAsync()).Split("HTTP/1.1 ").Skip(1).Select(part => part[..3]));
        }
        Assert.Equal("200 404 200", await SendAsync());
        _d.Faults.Next(Fault.PartialBatch(2)).Next(Fault.SwappedBatchParts());
        Assert.Equal("200 404", await SendAsync());
        Assert.Equal("200 404 200", await SendAsync());
    }

    [Fact]
    public async Task A_failed_part_of_a_batch_leaves_nothing_behind()
    {
        using var client = _d.Client();
        // The account is created first, then the case fails because of its key.
        const string Body = """{"smp_title":"x","smp_number":"C-1","smp_AccountId":{"name":"Left over"}}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, "$batch")
        {
            Content = new StringContent($"--b\r\nContent-Type: application/http\r\n\r\nPOST smp_cases HTTP/1.1\r\nContent-Type: application/json\r\n\r\n{Body}\r\n--b--\r\n", Encoding.UTF8),
        };
        request.Content.Headers.ContentType = new("multipart/mixed") { Parameters = { new("boundary", "b") } };
        using var response = await client.SendAsync(request);
        Assert.Equal(412, (int)response.StatusCode);
        Assert.Equal("smp_case", Assert.Single(_d.Requests.Writes).Table);
        Assert.DoesNotContain(_d.Rows("account"), r => Equals(r["name"], "Left over"));
    }

    [Fact]
    public async Task A_request_waits_and_a_cancelled_one_is_marked()
    {
        using var client = _d.Client();
        var gate = new TaskCompletionSource();
        _d.Faults.Next(Fault.Until(gate.Task)).Next(Fault.Delay(TimeSpan.FromSeconds(30)));
        var waiting = client.GetAsync("WhoAmI");
        await Eventually.TrueAsync(() => _d.Requests.Count == 1);
        var running = Assert.Single(_d.Requests.All);
        var finished = running.Finished;
        Assert.False(finished.IsCompleted);
        Assert.False(waiting.IsCompleted);
        gate.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await waiting).StatusCode);
        await finished.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(finished, running.Finished);

        using var limit = new CancellationTokenSource();
        var delayed = client.GetAsync("WhoAmI", limit.Token);
        await Eventually.TrueAsync(() => _d.Requests.Count == 2);
        await limit.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delayed);
        await _d.Requests.All[1].Finished.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(_d.Requests.All[1].Aborted);
    }

    [Fact]
    public async Task Too_many_requests_are_refused_until_the_window_has_passed()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        _d.Time = time;
        _d.Limits.RequestsPerFiveMinutes = 2;
        _d.Application("other", _d.Administrator);
        using var client = _d.Client();
        using var first = await client.GetAsync("WhoAmI");
        Assert.Equal("1", first.Headers.GetValues("x-ms-ratelimit-burst-remaining-xrm-requests").Single());
        time.Advance(TimeSpan.FromSeconds(100));
        (await client.GetAsync("WhoAmI")).Dispose();
        using var refused = await client.GetAsync("WhoAmI");
        Assert.Equal((429, "0x80072322", 200.0), ((int)refused.StatusCode, await CodeAsync(refused), refused.Headers.RetryAfter!.Delta!.Value.TotalSeconds));
        using var other = _d.Client("other");
        Assert.Equal(200, (int)(await other.GetAsync("WhoAmI")).StatusCode);
        time.Advance(TimeSpan.FromSeconds(200));
        Assert.Equal(200, (int)(await client.GetAsync("WhoAmI")).StatusCode);
    }

    [Fact]
    public async Task Too_many_simultaneous_requests_are_refused()
    {
        _d.Limits.ConcurrentRequests = 1;
        var gate = new TaskCompletionSource();
        _d.Faults.Next(Fault.Until(gate.Task));
        using var client = _d.Client();
        var first = client.GetAsync("WhoAmI");
        await Eventually.TrueAsync(() => _d.Requests.Count == 1);
        using var second = await client.GetAsync("WhoAmI");
        gate.SetResult();
        Assert.Equal((429, "0x80072326"), ((int)second.StatusCode, await CodeAsync(second)));
        Assert.Equal(200, (int)(await first).StatusCode);
    }

    [Fact]
    public async Task Long_addresses_are_refused()
    {
        using var client = _d.Client();
        async Task<int> SendAsync(int length)
        {
            var start = new Uri(_d.Api, "smp_cases?$select=smp_number&tag=").ToString();
            using var response = await client.GetAsync(start + new string('x', length - start.Length));
            return (int)response.StatusCode;
        }
        Assert.Equal((200, 400, 414), (await SendAsync(31_644), await SendAsync(31_645), await SendAsync(33_000)));
    }

    [Fact]
    public async Task What_is_not_simulated_is_refused_loudly()
    {
        using var client = _d.Client();
        using var response = await client.GetAsync($"smp_cases?fetchXml={Uri.EscapeDataString("<fetch aggregate=\"true\"><entity name=\"smp_case\"><attribute name=\"smp_number\" alias=\"n\" aggregate=\"count\"/></entity></fetch>")}");
        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
    }

    /// <summary>Speed tests of Portaqor use the fake, so it must not be the slow part.</summary>
    [Fact]
    public async Task Questions_about_one_row_are_quick_in_a_large_table()
    {
        for (var i = 0; i < 20_000; i++) _d.Add("smp_case", new { smp_number = $"N-{i}", smp_accountid = _north, smp_contactid = _contact });
        using var client = _d.Client();
        var path = "smp_cases?fetchXml=" + Uri.EscapeDataString($"<fetch top=\"1\"><entity name=\"smp_case\"><attribute name=\"smp_number\"/><filter><condition attribute=\"smp_caseid\" operator=\"eq\" value=\"{_case}\"/>" +
            $"<link-entity name=\"account\" from=\"accountid\" to=\"smp_accountid\" link-type=\"any\"><filter><condition attribute=\"accountid\" operator=\"eq\" value=\"{_north}\"/></filter></link-entity></filter></entity></fetch>");
        Assert.Equal(["C-1"], await NumbersAsync(client, path: path));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Parallel.ForEachAsync(Enumerable.Range(0, 2000), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (_, _) => await NumbersAsync(client, path: path));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"2,000 questions took {watch.Elapsed.TotalSeconds:0.0} s.");
        TestContext.Current.TestOutputHelper!.WriteLine($"2,000 questions took {watch.Elapsed.TotalSeconds:0.00} s.");
    }

    // ------------------------------------------------------------------------------------------------ change tracking

    [Fact]
    public async Task Changes_come_in_pages_and_nothing_is_lost_between_them()
    {
        using var client = _d.Client();
        client.DefaultRequestHeaders.Add("Prefer", "odata.track-changes,odata.maxpagesize=1");
        async Task<(string[] Numbers, string? Next, string? Delta)> GetAsync(string address)
        {
            var page = await ReadAsync(await client.GetAsync(address));
            return ([.. page["value"]!.AsArray().Select(r => (string?)r!["smp_number"] ?? $"deleted {r["id"]}")], (string?)page["@odata.nextLink"], (string?)page["@odata.deltaLink"]);
        }

        var first = await GetAsync("smp_cases?$select=smp_number");
        Assert.Equal((1, true, false), (first.Numbers.Length, first.Next is not null, first.Delta is not null));
        _d.Update("smp_case", _case, new { smp_title = "Changed between the pages" });
        var second = await GetAsync(first.Next!);
        Assert.Equal((true, false), (second.Delta is not null, second.Next is not null));
        Assert.Equal(["C-1"], (await GetAsync(second.Delta!)).Numbers);

        _d.Delete("smp_case", _case);
        Assert.Equal([$"deleted {_case}"], (await GetAsync(second.Delta!)).Numbers);
        _d.ExpireChangeTracking();
        using var expired = await client.GetAsync(second.Delta);
        Assert.Equal((400, "0x80044352"), ((int)expired.StatusCode, await CodeAsync(expired)));
    }

    // ------------------------------------------------------------------------------------------------ files

    [Theory]
    [InlineData("a.txt", 10, null)]
    [InlineData("a.txt", 80, "0x80044a02")]
    [InlineData("a.EXE", 10, "0x80043e09")]
    public async Task Files_have_a_limit_and_blocked_types(string name, int bytes, string? code)
    {
        _d.Update("organization", _d.OrganizationId, new { maxuploadfilesize = 100 });
        using var client = _d.Client();
        using var response = await client.PostAsJsonAsync("annotations", new Dictionary<string, object>
        {
            ["filename"] = name, ["documentbody"] = Convert.ToBase64String(new byte[bytes]), ["objectid_smp_case@odata.bind"] = $"/smp_cases({_case})",
        });
        if (code is null) Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        else Assert.Equal((400, code), ((int)response.StatusCode, await CodeAsync(response)));
        Assert.Equal(code is null ? 1 : 0, _d.Rows("annotation").Count);
    }

    // ------------------------------------------------------------------------------------------------ events

    [Fact]
    public async Task Events_are_sent_after_the_change_and_repeated_once()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        foreach (var message in new[] { "Create", "Update", "Delete" }) _d.AddWebhook("smp_case", message, new Uri(receiver.Url, "/hook"), "x-key", "invented");
        receiver.Script.Next(Reply.Busy(503, 1));
        using var client = _d.Client();

        (await client.PatchAsJsonAsync($"smp_cases({_case})?tag=mine", new { smp_title = "Changed" })).EnsureSuccessStatusCode();
        var received = await receiver.WaitForAsync(2);
        Assert.Equal(received[0].Text, received[1].Text);
        Assert.Equal(("Update", "smp_case", "invented"), (received[0].Headers["x-ms-dynamics-request-name"], received[0].Headers["x-ms-dynamics-entity-name"], received[0].Headers["x-key"]));
        var body = JsonNode.Parse(received[0].Text)!;
        Assert.Equal((_case, _d.OrganizationId, _d.Applications[0].UserId),
            ((Guid)body["PrimaryEntityId"]!, (Guid)body["OrganizationId"]!, (Guid)body["InitiatingUserId"]!));
        Assert.Contains(body["SharedVariables"]!.AsArray(), v => (string?)v!["key"] == "tag" && (string?)v["value"] == "mine");
        var target = body["InputParameters"]![0]!["value"]!;
        Assert.Contains(target["Attributes"]!.AsArray(), a => (string?)a!["key"] == "smp_title" && (string?)a["value"] == "Changed");
        Assert.Null(target["RowVersion"]);

        // The second delivery has arrived, and is noted only after its answer.
        await _d.WebhooksSentAsync();
        // A failure that is no gateway error loses the event.
        receiver.Script.Next(Reply.Status(500));
        (await client.DeleteAsync($"smp_cases({_case})")).EnsureSuccessStatusCode();
        await _d.WebhooksSentAsync();
        Assert.Equal([503, 204, 500], _d.WebhookDeliveries.Select(d => d.Status));

        // Nothing is sent for a change that failed.
        using var failed = await client.PostAsJsonAsync("smp_cases", new { smp_title = "x", smp_number = "C-2" });
        Assert.Equal(412, (int)failed.StatusCode);
        await _d.WebhooksSentAsync();
        Assert.Equal(3, receiver.Requests.Count);
    }

    [Fact]
    public async Task A_large_event_comes_without_the_row()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        _d.AddWebhook("annotation", "Create", receiver.Url);
        _d.Add("annotation", new { subject = "Large", documentbody = Convert.ToBase64String(new byte[300_000]), objectid = new Reference("smp_case", _case) });
        await _d.WebhooksSentAsync();
        var request = Assert.Single(receiver.Requests);
        Assert.Equal("true", request.Headers["x-ms-dynamics-msg-size-exceeded"]);
        var body = JsonNode.Parse(request.Text)!.AsObject();
        Assert.False(body.ContainsKey("InputParameters"));
        Assert.True(body.ContainsKey("PrimaryEntityId"));
    }

    [Fact]
    public async Task An_unavailable_organization_does_not_answer()
    {
        using var client = _d.Client();
        _d.Available = false;
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("WhoAmI"));
        _d.Available = true;
        Assert.Equal(200, (int)(await client.GetAsync("WhoAmI")).StatusCode);
    }
}
