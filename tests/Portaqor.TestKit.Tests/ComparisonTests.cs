using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace Portaqor.TestKit.Tests;

/// <summary>
/// Sends the same requests to <see cref="FakeDataverse"/> and to Mirage, which hold the same rows, and compares the answers. It keeps the fake honest:
/// tests of Portaqor may rely only on behaviour that two independent simulations share, or that Microsoft documents.
/// </summary>
[Collection("Mirage")]
public sealed partial class ComparisonTests(MirageFixture mirage, ITestOutputHelper output)
{
    /// <summary>
    /// One request. Its text can name parts of earlier answers: {api}, {etag}, {old}, {next}, {delta}, {cookie}, {file}.
    /// </summary>
    private sealed record Case(string Name, string Method, string Path, string? Body = null, string? Prefer = null, string Identity = "setup", params (string Name, string Value)[] Headers);

    private const string Everything = "odata.include-annotations=\"*\"";
    private const string Case1 = "smp_cases(ca5e0000-0000-4000-8000-000000000001)", Case2 = "smp_cases(ca5e0000-0000-4000-8000-000000000002)";
    private const string New = "ca5e0000-0000-4000-8000-0000000000f1", Missing = "ca5e0000-0000-4000-8000-0000000000ff";
    private const string North = "0a000000-0000-4000-8000-000000000002", Group = "0a000000-0000-4000-8000-000000000001";
    private const string Ada = "0c000000-0000-4000-8000-000000000001";

    private static Case Get(string name, string path, string? prefer = null) => new(name, "GET", path, Prefer: prefer);

    private static Case Fetch(string name, string filter, string attributes = "<attribute name=\"smp_number\"/>", string fetch = "", string? prefer = null, string set = "smp_cases", string table = "smp_case") =>
        new(name, "GET", $"{set}?fetchXml={Uri.EscapeDataString($"<fetch {fetch}><entity name=\"{table}\">{attributes}{filter}</entity></fetch>")}", Prefer: prefer);

    private static Case Where(string attribute, string op, params string[] values) => Fetch($"{attribute} {op} {string.Join(", ", values)}", values.Length > 1 || op is "in" or "not-in"
        ? $"<filter><condition attribute=\"{attribute}\" operator=\"{op}\">{string.Concat(values.Select(v => $"<value>{v}</value>"))}</condition></filter>"
        : $"<filter><condition attribute=\"{attribute}\" operator=\"{op}\"{(values.Length == 0 ? "" : $" value=\"{values[0]}\"")}/></filter>");

    private static Case Batch(string name, string? prefer, params string[] parts) => new(name, "POST", "$batch",
        string.Concat(parts.Select(p => $"--b\r\n{p}\r\n")) + "--b--\r\n", prefer);

    private static string Part(string method, string path, string? body = null, string headers = "", string id = "") =>
        $"Content-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n{(id.Length == 0 ? "" : $"Content-ID: {id}\r\n")}\r\n{method} /api/data/v9.2/{path} HTTP/1.1\r\n" +
        $"{(body is null ? "" : "Content-Type: application/json\r\n")}{headers}\r\n{body}";

    private static string ChangeSet(params string[] parts) => "Content-Type: multipart/mixed; boundary=c\r\n\r\n" + string.Concat(parts.Select(p => $"--c\r\n{p}\r\n")) + "--c--";

    private static readonly Case[] Cases =
    [
        // People and versions
        new("nobody", "GET", "WhoAmI", Identity: ""),
        Get("who am I", "WhoAmI"),
        Get("unknown set", "smp_nothings"),
        Get("unknown option", "smp_cases?$nothing=1"),
        new("GET of an action", "GET", "UploadBlock"),
        new("privilege missing", "GET", "smp_cases?$select=smp_number", Identity: "staffcheck"),
        new("may not act for others", "GET", "smp_cases?$select=smp_number&$top=1", Identity: "noimpersonation", Headers: ("MSCRMCallerID", "{staff}")),
        new("empty caller is ignored", "GET", "smp_cases?$select=smp_number&$top=1", Headers: ("MSCRMCallerID", "")),
        new("unknown caller", "GET", "WhoAmI", Headers: ("MSCRMCallerID", Missing)),
        new("malformed caller", "GET", "WhoAmI", Headers: ("MSCRMCallerID", "nobody")),
        new("unknown object ID", "GET", "WhoAmI", Headers: ("CallerObjectId", Missing)),

        Get("roles of staff", "RetrieveAadUserRoles(DirectoryObjectId=5aff0000-0000-4000-8000-000000000001)?$select=name"),
        Get("access of a user", $"systemusers({{staff}})/Microsoft.Dynamics.CRM.RetrievePrincipalAccess(Target=@t)?@t={{\"@odata.id\":\"{Case1}\"}}"),
        Get("access to a missing row", $"systemusers({{staff}})/Microsoft.Dynamics.CRM.RetrievePrincipalAccess(Target=@t)?@t={{\"@odata.id\":\"smp_cases({Missing})\"}}"),
        Get("access to a row without owner", $"systemusers({{staff}})/Microsoft.Dynamics.CRM.RetrievePrincipalAccess(Target=@t)?@t={{\"@odata.id\":\"smp_imports(1a907000-0000-4000-8000-000000000001)\"}}"),

        // One row
        Get("one row", $"{Case1}?$select=smp_number,smp_title,smp_priority,_smp_accountid_value,_smp_requestedbyid_value"),
        Get("one row with annotations", $"{Case1}?$select=smp_number,smp_priority,_smp_accountid_value,statecode", Everything),
        Get("row by key", "smp_cases(smp_number='C-1002')?$select=smp_title"),
        Get("row by wrong key value", "smp_cases(smp_number='C-9')?$select=smp_title"),
        Get("row by column that is no key", "smp_cases(smp_postcode='90101')?$select=smp_title"),
        Get("missing row", $"smp_cases({Missing})?$select=smp_title"),
        Get("malformed ID", "smp_cases(not-a-guid)?$select=smp_title"),
        Get("unknown column", $"{Case1}?$select=smp_nothing"),
        Get("one property", $"{Case1}/smp_title"),
        Get("expanded lookup", $"{Case1}?$select=smp_number&$expand=smp_AccountId($select=name)"),
        Get("expanded collection", $"accounts({Group})?$select=name&$expand=account_parent_account($select=name;$orderby=name)"),
        Get("linked rows", $"{Case1}/smp_case_smp_tag?$select=smp_name"),

        // Lists
        Get("sorted and limited", "smp_cases?$select=smp_number&$orderby=smp_number desc&$top=3"),
        Get("filter eq", "smp_cases?$select=smp_number&$filter=smp_number eq 'C-1003'"),
        Get("filter with and, or, not", "smp_cases?$select=smp_number&$orderby=smp_number&$filter=(smp_priority eq 192350002 or not contains(smp_title,'door')) and statecode eq 0"),
        Get("filter null", "smp_cases?$select=smp_number&$orderby=smp_number&$filter=_smp_accountid_value eq null"),
        Get("filter over a lookup", "smp_cases?$select=smp_number&$orderby=smp_number&$filter=smp_AccountId/name eq 'Ostrel Trading'"),
        Get("filter any", "smp_cases?$select=smp_number&$filter=smp_case_smp_tag/any(t:t/smp_name eq 'Urgent')"),
        Get("filter In", "smp_cases?$select=smp_number&$orderby=smp_number&$filter=Microsoft.Dynamics.CRM.In(PropertyName='smp_number',PropertyValues=['C-1001','C-1004'])"),
        Get("filter on unknown column", "smp_cases?$select=smp_number&$filter=smp_nothing eq 1"),
        Get("count", "smp_cases?$select=smp_number&$count=true&$top=1"),
        Get("count alone", "smp_cases/$count"),
        Get("top 0", "smp_cases?$select=smp_number&$top=0"),
        Get("first page", "smp_cases?$select=smp_number&$orderby=smp_number", "odata.maxpagesize=4"),
        Get("next page", "{next}", "odata.maxpagesize=4"),

        // FetchXML
        Fetch("fetch all annotations", "<order attribute=\"smp_number\"/>", "<attribute name=\"smp_number\"/><attribute name=\"smp_priority\"/><attribute name=\"smp_accountid\"/>", "top=\"2\"", Everything),
        Fetch("fetch page 1", "<order attribute=\"smp_number\"/>", fetch: "count=\"4\"", prefer: "odata.include-annotations=\"Microsoft.Dynamics.CRM.fetchxmlpagingcookie,Microsoft.Dynamics.CRM.morerecords\""),
        Fetch("fetch page 2 with cookie", "<order attribute=\"smp_number\"/>", fetch: "count=\"4\" page=\"2\" paging-cookie=\"{cookie}\"", prefer: Everything),
        Fetch("fetch page 3 without cookie", "<order attribute=\"smp_number\"/>", fetch: "count=\"4\" page=\"3\"", prefer: Everything),
        Fetch("broken cookie", "", fetch: "count=\"4\" page=\"2\" paging-cookie=\"nonsense\""),
        Fetch("fetch total", "<order attribute=\"smp_number\"/>", fetch: "count=\"1\" returntotalrecordcount=\"true\"", prefer: Everything),
        Fetch("top with count", "", fetch: "top=\"1\" count=\"1\""),
        Fetch("distinct", "<order attribute=\"smp_priority\"/>", "<attribute name=\"smp_priority\"/>", "distinct=\"true\""),
        Fetch("order by choice", "<order attribute=\"smp_priority\"/><order attribute=\"smp_number\"/>", "<attribute name=\"smp_priority\"/>"),
        Fetch("order by the number of a choice", "<order attribute=\"smp_priority\"/><order attribute=\"smp_number\"/>", "<attribute name=\"smp_priority\"/>", "useraworderby=\"true\""),
        Fetch("alias", "<filter><condition attribute=\"smp_number\" operator=\"eq\" value=\"C-1001\"/></filter>", "<attribute name=\"smp_title\" alias=\"heading\"/>"),
        Fetch("empty filter", "<filter/><order attribute=\"smp_number\"/>"),
        Fetch("unknown attribute", "", "<attribute name=\"smp_nothing\"/>"),
        Fetch("unknown table", "", table: "smp_nothing"),
        Fetch("table of another set", "", "", table: "account"),
        new("no XML", "GET", "smp_cases?fetchXml=%3Cfetch"),
        Fetch("unknown operator", "<filter><condition attribute=\"smp_number\" operator=\"resembles\" value=\"x\"/></filter>"),
        Fetch("missing value", "<filter><condition attribute=\"smp_number\" operator=\"eq\"/></filter>"),
        Fetch("empty in", "<filter><condition attribute=\"smp_number\" operator=\"in\"/></filter>"),
        Fetch("unknown alias", "<filter><condition entityname=\"zz\" attribute=\"smp_number\" operator=\"eq\" value=\"1\"/></filter>"),
        Fetch("501 conditions", $"<filter type=\"or\">{string.Concat(Enumerable.Repeat("<condition attribute=\"smp_number\" operator=\"null\"/>", 501))}</filter>"),
        Fetch("16 joins", string.Concat(Enumerable.Range(0, 16).Select(i => $"<link-entity name=\"account\" from=\"accountid\" to=\"smp_accountid\" alias=\"a{i}\" link-type=\"outer\"/>"))),
        Fetch("inner join", "<link-entity name=\"account\" from=\"accountid\" to=\"smp_accountid\" alias=\"a\"><attribute name=\"name\"/><attribute name=\"parentaccountid\"/></link-entity><order attribute=\"smp_number\"/>", prefer: Everything),
        Fetch("outer join", "<link-entity name=\"account\" from=\"accountid\" to=\"smp_accountid\" link-type=\"outer\" alias=\"a\"><attribute name=\"name\"/></link-entity><order attribute=\"smp_number\"/>"),
        Fetch("condition on an outer join", "<link-entity name=\"account\" from=\"accountid\" to=\"smp_accountid\" link-type=\"outer\" alias=\"a\"/><filter><condition entityname=\"a\" attribute=\"accountid\" operator=\"null\"/></filter>"),
        Fetch("join without alias", "<link-entity name=\"account\" from=\"accountid\" to=\"smp_accountid\"><attribute name=\"name\"/></link-entity>", fetch: "top=\"1\""),
        Fetch("join that repeats rows", "<link-entity name=\"smp_case\" from=\"smp_accountid\" to=\"accountid\" alias=\"c\"/><order attribute=\"name\"/>", "<attribute name=\"name\"/>", set: "accounts", table: "account"),
        .. new[] { "any", "not any", "all", "not all" }.Select(type => Fetch($"link-type {type}",
            $"<filter type=\"or\"><condition attribute=\"smp_number\" operator=\"eq\" value=\"C-1010\"/><link-entity name=\"smp_workorder\" from=\"smp_caseid\" to=\"smp_caseid\" link-type=\"{type}\"><filter><condition attribute=\"smp_status\" operator=\"eq\" value=\"192350001\"/></filter></link-entity></filter><order attribute=\"smp_number\"/>")),
        Fetch("any through many-to-many", "<filter><link-entity name=\"smp_case_smp_tag\" from=\"smp_caseid\" to=\"smp_caseid\" link-type=\"any\"><filter><link-entity name=\"smp_tag\" from=\"smp_tagid\" to=\"smp_tagid\" link-type=\"any\"><filter><condition attribute=\"smp_name\" operator=\"eq\" value=\"Urgent\"/></filter></link-entity></filter></link-entity></filter>"),
        Fetch("unknown link type", "<link-entity name=\"account\" from=\"accountid\" to=\"smp_accountid\" link-type=\"sideways\"/>"),
        Fetch("link without columns", "<link-entity name=\"account\"/>"),
        .. new[] { "under", "eq-or-under", "above", "eq-or-above", "not-under" }.Select(op => Fetch($"account {op}",
            $"<filter><condition attribute=\"accountid\" operator=\"{op}\" value=\"{North}\"/></filter><order attribute=\"name\"/>", "<attribute name=\"name\"/>", set: "accounts", table: "account")),
        Fetch("hierarchy on a lookup", $"<filter><condition attribute=\"smp_accountid\" operator=\"under\" value=\"{North}\"/></filter>"),

        Fetch("by ID", $"<filter><condition attribute=\"smp_caseid\" operator=\"eq\" value=\"{Case1[10..^1]}\"/><condition attribute=\"smp_priority\" operator=\"not-null\"/></filter>"),
        Fetch("by ID or something else", $"<filter type=\"or\"><condition attribute=\"smp_caseid\" operator=\"eq\" value=\"{Case1[10..^1]}\"/><condition attribute=\"smp_number\" operator=\"eq\" value=\"C-1002\"/></filter><order attribute=\"smp_number\"/>"),
        Fetch("by several IDs", $"<filter><condition attribute=\"smp_caseid\" operator=\"in\"><value>{Case1[10..^1]}</value><value>{Case2[10..^1]}</value><value>{Missing}</value></condition></filter><order attribute=\"smp_number\" descending=\"true\"/>"),

        // Operators
        Where("smp_number", "eq", "c-1001"), Where("smp_number", "ne", "C-1001"), Where("smp_accountid", "ne", North), Where("smp_accountid", "null"), Where("smp_accountid", "not-null"),
        Where("smp_number", "in", "C-1001", "C-1002"), Where("smp_accountid", "not-in", North, Group), Where("smp_number", "gt", "C-1008"), Where("smp_number", "le", "C-1002"),
        Where("smp_title", "like", "%window%"), Where("smp_title", "not-like", "%e%"), Where("smp_title", "begins-with", "br"), Where("smp_title", "not-begin-with", "L"),
        Where("smp_title", "ends-with", "late"), Where("smp_title", "not-end-with", "n"), Where("smp_title", "like", "[bp]%"), Where("smp_title", "like", "100[%]"),
        Where("smp_priority", "between", "192350001", "192350002"), Where("smp_priority", "not-between", "192350001", "192350002"), Where("smp_priority", "eq", "high"),
        Where("smp_accountid", "eq", "nonsense"), Where("createdon", "today"), Where("createdon", "last-x-days", "1"), Where("createdon", "last-x-days", "0"),
        Where("createdon", "yesterday"), Where("createdon", "on-or-before", "2020-01-01"), Where("createdon", "on-or-after", "2020-01-01"), Where("createdon", "olderthan-x-days", "1"),
        Where("createdon", "next-seven-days"), Where("createdon", "this-year"), Where("createdon", "eq", "nonsense"),

        // Create
        new("create", "POST", "smp_cases", $$"""{"smp_caseid":"{{New}}","smp_title":"New","smp_number":"N-1","smp_AccountId@odata.bind":"/accounts({{North}})"}"""),
        new("create the same ID", "POST", "smp_cases", $$"""{"smp_caseid":"{{New}}","smp_title":"New"}"""),
        new("create the same key", "POST", "smp_cases", """{"smp_title":"New","smp_number":"N-1"}"""),
        new("create with answer", "POST", "smp_cases?$select=smp_title,smp_priority,statuscode", """{"smp_title":"Second","smp_priority":192350001}""", "return=representation"),
        new("unknown property", "POST", "smp_cases", """{"smp_nothing":1}"""),
        new("wrong type", "POST", "smp_cases", """{"smp_title":5}"""),
        new("no JSON", "POST", "smp_cases", "{"),
        new("unknown choice", "POST", "smp_cases", """{"smp_title":"x","smp_priority":5}"""),
        new("text too long", "POST", "smp_cases", $$"""{"smp_title":"x","smp_number":"{{new string('n', 21)}}"}"""),
        new("bind to a missing row", "POST", "smp_cases", $$"""{"smp_title":"x","smp_AccountId@odata.bind":"/accounts({{Missing}})"}"""),
        new("bind with the wrong name", "POST", "smp_cases", $$"""{"smp_title":"x","smp_accountid@odata.bind":"/accounts({{North}})"}"""),
        new("bind to an unknown set", "POST", "smp_cases", $$"""{"smp_title":"x","smp_AccountId@odata.bind":"/nothings({{North}})"}"""),
        new("write a lookup value", "POST", "smp_cases", $$"""{"smp_title":"x","_smp_accountid_value":"{{North}}"}"""),
        new("numbers and dates", "POST", "smp_imports?$select=smp_quantity,smp_amount", """{"smp_name":"n","smp_quantity":"7","smp_amount":1.239}""", "return=representation"),

        // Change
        Get("version before", $"smp_cases({New})?$select=smp_title"),
        new("change", "PATCH", $"smp_cases({New})", """{"smp_title":"Changed"}""", Headers: ("If-Match", "{etag}")),
        new("change with an old version", "PATCH", $"smp_cases({New})", """{"smp_title":"Again"}""", Headers: ("If-Match", "{etag}")),
        new("change with answer", "PATCH", $"smp_cases({New})?$select=smp_title,_smp_accountid_value", """{"smp_AccountId@odata.bind":null}""", "return=representation", Headers: ("If-Match", "*")),
        new("change a missing row", "PATCH", $"smp_cases({Missing})", """{"smp_title":"x"}""", Headers: ("If-Match", "*")),
        new("only create", "PATCH", $"smp_cases({New})", """{"smp_title":"x"}""", Headers: ("If-None-Match", "*")),
        new("upsert by ID", "PATCH", "smp_cases(ca5e0000-0000-4000-8000-0000000000f2)", """{"smp_title":"Upserted","smp_number":"N-2"}"""),
        new("upsert by key", "PATCH", "smp_imports(smp_externalid='EXT-9')?$select=smp_externalid,smp_name", """{"smp_name":"Nine"}""", "return=representation"),
        new("upsert by key again", "PATCH", "smp_imports(smp_externalid='EXT-9')?$select=smp_externalid,smp_name", """{"smp_name":"Nine again"}""", "return=representation"),
        new("deactivate", "PATCH", $"smp_cases({New})?$select=statecode,statuscode", """{"statecode":1}""", "return=representation", Headers: ("If-Match", "*")),
        new("wrong status", "PATCH", $"smp_cases({New})", """{"statecode":0,"statuscode":2}""", Headers: ("If-Match", "*")),
        new("set a lookup by reference", "PUT", $"smp_cases({New})/smp_AccountId/$ref", $$"""{"@odata.id":"{api}accounts({{North}})"}"""),
        new("relative reference", "PUT", $"smp_cases({New})/smp_AccountId/$ref", $$"""{"@odata.id":"accounts({{North}})"}"""),
        new("empty a lookup by reference", "DELETE", $"smp_cases({New})/smp_AccountId/$ref"),
        new("link", "POST", $"smp_cases({New})/smp_case_smp_tag/$ref", """{"@odata.id":"{api}smp_tags(7a600000-0000-4000-8000-000000000002)"}"""),
        new("link again", "POST", $"smp_cases({New})/smp_case_smp_tag/$ref", """{"@odata.id":"{api}smp_tags(7a600000-0000-4000-8000-000000000002)"}"""),
        Get("after the link", $"smp_cases({New})/smp_case_smp_tag?$select=smp_name"),
        new("unlink", "DELETE", $"smp_cases({New})/smp_case_smp_tag(7a600000-0000-4000-8000-000000000002)/$ref"),
        new("link a missing row", "POST", $"smp_cases({New})/smp_case_smp_tag/$ref", $$"""{"@odata.id":"{api}smp_tags({{Missing}})"}"""),
        new("delete with an old version", "DELETE", $"smp_cases({New})", Headers: ("If-Match", "W/\"1\"")),
        new("delete", "DELETE", $"smp_cases({New})"),
        new("delete again", "DELETE", $"smp_cases({New})"),

        // Batch
        Batch("batch of reads", null, Part("GET", $"{Case1}?$select=smp_number"), Part("GET", "accounts?$select=name&$top=1&$orderby=name")),
        Batch("batch stops at a failure", null, Part("GET", $"smp_cases({Missing})?$select=smp_number"), Part("GET", $"{Case1}?$select=smp_number")),
        Batch("batch continues", "odata.continue-on-error", Part("GET", $"smp_cases({Missing})?$select=smp_number"), Part("GET", $"{Case1}?$select=smp_number")),
        Batch("change set", null, ChangeSet(Part("POST", "smp_cases", $$"""{"smp_caseid":"{{New}}","smp_title":"In a set"}""", id: "1"),
            Part("POST", "smp_workorders", """{"smp_name":"Uses it","smp_CaseId@odata.bind":"$1"}""", id: "2"))),
        Batch("change set that fails", null, ChangeSet(Part("PATCH", Case2, """{"smp_title":"Lost"}""", "If-Match: *\r\n", "1"), Part("PATCH", Case2, """{"smp_title":"x"}""", "If-Match: W/\"1\"\r\n", "2"))),
        Get("nothing of it stayed", $"{Case2}?$select=smp_title"),
        Batch("read in a change set", null, ChangeSet(Part("GET", Case1, id: "1"))),
        Batch("change set without Content-ID", null, ChangeSet(Part("DELETE", Case1))),
        Batch("unknown caller in a part", null, Part("GET", "WhoAmI", headers: $"MSCRMCallerID: {Missing}\r\n")),
        new("delete with its children", "DELETE", $"smp_cases({New})"),
        Get("the child is gone", "smp_workorders?$select=smp_name&$filter=smp_name eq 'Uses it'"),

        // Many rows at once
        new("create several", "POST", "smp_imports/Microsoft.Dynamics.CRM.CreateMultiple", """{"Targets":[{"@odata.type":"Microsoft.Dynamics.CRM.smp_import","smp_name":"a","smp_externalid":"M-1"},{"@odata.type":"Microsoft.Dynamics.CRM.smp_import","smp_name":"b","smp_externalid":"M-2"}]}"""),
        new("create several with a duplicate", "POST", "smp_imports/Microsoft.Dynamics.CRM.CreateMultiple", """{"Targets":[{"@odata.type":"Microsoft.Dynamics.CRM.smp_import","smp_name":"c","smp_externalid":"M-3"},{"@odata.type":"Microsoft.Dynamics.CRM.smp_import","smp_name":"d","smp_externalid":"M-1"}]}"""),
        Get("none of them stayed", "smp_imports?$select=smp_name&$filter=smp_externalid eq 'M-3'"),
        new("update several", "POST", "smp_cases/Microsoft.Dynamics.CRM.UpdateMultiple", """{"Targets":[{"@odata.type":"Microsoft.Dynamics.CRM.smp_case","smp_caseid":"ca5e0000-0000-4000-8000-000000000003","smp_title":"Changed 3"}]}"""),
        new("update several, one missing", "POST", "smp_cases/Microsoft.Dynamics.CRM.UpdateMultiple", $$"""{"Targets":[{"@odata.type":"Microsoft.Dynamics.CRM.smp_case","smp_caseid":"{{Missing}}","smp_title":"x"}]}"""),
        new("upsert several", "POST", "smp_cases/Microsoft.Dynamics.CRM.UpsertMultiple", """{"Targets":[{"@odata.type":"Microsoft.Dynamics.CRM.smp_case","@odata.id":"smp_cases(smp_number='C-1004')","smp_title":"Changed 4"},{"@odata.type":"Microsoft.Dynamics.CRM.smp_case","@odata.id":"smp_cases(smp_number='U-1')","smp_title":"Added"}]}"""),
        Get("after the upsert", "smp_cases?$select=smp_number,smp_title&$orderby=smp_number&$filter=smp_number eq 'U-1' or smp_number eq 'C-1004'"),
        new("several without a type", "POST", "smp_imports/Microsoft.Dynamics.CRM.CreateMultiple", """{"Targets":[{"smp_name":"a"}]}"""),
        new("several, but none", "POST", "smp_imports/Microsoft.Dynamics.CRM.CreateMultiple", """{"Targets":[]}"""),
        new("delete several", "POST", "smp_cases/Microsoft.Dynamics.CRM.DeleteMultiple", """{"Targets":[{"@odata.type":"Microsoft.Dynamics.CRM.smp_case","smp_caseid":"ca5e0000-0000-4000-8000-000000000005"}]}"""),

        // Files
        new("start an upload", "POST", "InitializeAnnotationBlocksUpload", """{"Target":{"@odata.type":"Microsoft.Dynamics.CRM.annotation","annotationid":"07e00000-0000-4000-8000-0000000000f1","filename":"a.txt","mimetype":"text/plain"}}"""),
        new("upload a block", "POST", "UploadBlock", """{"FileContinuationToken":"{file}","BlockId":"QQ==","BlockData":"aGVsbG8g"}"""),
        new("upload another block", "POST", "UploadBlock", """{"FileContinuationToken":"{file}","BlockId":"Qg==","BlockData":"d29ybGQ="}"""),
        new("finish the upload", "POST", "CommitAnnotationBlocksUpload", """{"FileContinuationToken":"{file}","BlockList":["QQ==","Qg=="],"Target":{"@odata.type":"Microsoft.Dynamics.CRM.annotation","annotationid":"07e00000-0000-4000-8000-0000000000f1","subject":"Up","filename":"a.txt","mimetype":"text/plain","objectid_smp_case@odata.bind":"/smp_cases(ca5e0000-0000-4000-8000-000000000001)"}}"""),
        Get("the note", "annotations(07e00000-0000-4000-8000-0000000000f1)?$select=subject,filename,filesize,isdocument,documentbody,objecttypecode,_objectid_value"),
        new("start a download", "POST", "InitializeAnnotationBlocksDownload", """{"Target":{"@odata.type":"Microsoft.Dynamics.CRM.annotation","annotationid":"07e00000-0000-4000-8000-0000000000f1"}}"""),
        new("download a block", "POST", "DownloadBlock", """{"FileContinuationToken":"{file}","Offset":6,"BlockLength":100}"""),
        new("download with a wrong token", "POST", "DownloadBlock", """{"FileContinuationToken":"nonsense","Offset":0,"BlockLength":100}"""),
        new("download a missing note", "POST", "InitializeAnnotationBlocksDownload", $$$"""{"Target":{"@odata.type":"Microsoft.Dynamics.CRM.annotation","annotationid":"{{{Missing}}}"}}"""),

        // Change tracking
        Get("track from the start", "smp_imports?$select=smp_name", "odata.track-changes"),
        new("a change to find", "PATCH", "smp_imports(1a907000-0000-4000-8000-000000000001)", """{"smp_name":"Tracked"}""", Headers: ("If-Match", "*")),
        new("a deletion to find", "DELETE", "smp_imports(1a907000-0000-4000-8000-000000000002)"),
        Get("changes since", "{delta}"),
        Get("no more changes", "{delta}"),
        Get("track with a filter", "smp_imports?$select=smp_name&$filter=smp_quantity eq 1", "odata.track-changes"),
        Get("track a table without tracking", "smp_cases?$select=smp_number", "odata.track-changes"),
        Get("track with nonsense", "smp_imports?$select=smp_name&$deltatoken=nonsense"),

        // Metadata
        Get("a table", "EntityDefinitions(LogicalName='smp_case')?$select=LogicalName,SchemaName,EntitySetName,PrimaryIdAttribute,PrimaryNameAttribute,OwnershipType,ChangeTrackingEnabled,HasNotes,IsIntersect"),
        Get("columns", "EntityDefinitions(LogicalName='smp_case')/Attributes?$select=LogicalName,SchemaName,AttributeType,IsValidForRead,IsValidForCreate,IsValidForUpdate&$filter=LogicalName eq 'smp_number' or LogicalName eq 'smp_accountid' or LogicalName eq 'smp_priority'"),
        Get("lookup targets", "EntityDefinitions(LogicalName='smp_case')/Attributes/Microsoft.Dynamics.CRM.LookupAttributeMetadata?$select=LogicalName,Targets&$filter=LogicalName eq 'smp_accountid'"),
        Get("keys", "EntityDefinitions(LogicalName='smp_case')/Keys?$select=LogicalName,KeyAttributes,EntityKeyIndexStatus"),
        Get("a relationship", "RelationshipDefinitions(SchemaName='smp_case_smp_workorder')/Microsoft.Dynamics.CRM.OneToManyRelationshipMetadata?$select=SchemaName,ReferencedEntity,ReferencedAttribute,ReferencingEntity,ReferencingAttribute,ReferencingEntityNavigationPropertyName,IsHierarchical"),
        Get("a many-to-many relationship", "RelationshipDefinitions(SchemaName='smp_case_smp_tag')/Microsoft.Dynamics.CRM.ManyToManyRelationshipMetadata?$select=SchemaName,Entity1LogicalName,Entity2LogicalName,IntersectEntityName,Entity1IntersectAttribute,Entity2IntersectAttribute"),
        Get("an unknown table", "EntityDefinitions(LogicalName='smp_nothing')?$select=LogicalName"),
        Get("an unknown relationship", "RelationshipDefinitions(SchemaName='smp_nothing')"),
    ];

    [Fact]
    public async Task The_fake_answers_like_Mirage()
    {
        Assert.True(Cases.Length >= 60);
        var environment = await mirage.EnvironmentAsync();
        await using var fake = await SampleWorld.LoadAsync();
        using var left = new Side(identity => fake.Client(identity), fake.Api, fake.Rows("systemuser").Single(user => user["azureactivedirectoryobjectid"] is Guid id && id == environment.Main.Staff["admin"]).Id);
        var staff = await StaffAsync(environment);
        using var right = new Side(identity => environment.Client(identity), new Uri(environment.Main.Dataverse, "/api/data/v9.2/"), staff);

        var known = KnownIds();
        var wrong = 0;
        foreach (var request in Cases)
        {
            var (a, b) = (await left.SendAsync(request, known), await right.SendAsync(request, known));
            if (a == b) continue;
            wrong++;
            output.WriteLine($"--- {request.Name}\nfake:   {a}\nmirage: {b}\n");
        }
        await environment.ResetAsync();
        Assert.True(wrong == 0, $"{wrong} of {Cases.Length} answers differ, see the output.");
    }

    /// <summary>Creates, changes, links and deletes a row on both sides and compares the events that arrive.</summary>
    [Fact]
    public async Task Events_have_the_same_fields()
    {
        var environment = await mirage.EnvironmentAsync();
        var (fake, _) = await SampleWorld.LoadWithSitesAsync();
        await using var __ = fake;
        var ours = await EventsAsync(fake.Client(), fake.Api, async receiver =>
        {
            foreach (var message in new[] { "Create", "Update", "Delete" }) fake.AddWebhook("smp_case", message, new Uri(receiver, "/v1/hooks/dataverse/case-changed"));
            foreach (var message in new[] { "Associate", "Disassociate" }) fake.AddWebhook(null, message, new Uri(receiver, "/v1/hooks/dataverse/roles-changed"));
            await Task.CompletedTask;
        });
        var theirs = await EventsAsync(environment.Client(), new Uri(environment.Main.Dataverse, "/api/data/v9.2/"), receiver => environment.AddSampleWebhooksAsync(receiver));
        await environment.ResetAsync();

        Assert.Equal(["Associate", "Create", "Delete", "Disassociate", "Update"], ours.Keys);
        Assert.Equal(ours.Keys, theirs.Keys);
        foreach (var (message, expected) in theirs) Assert.True(expected == ours[message], $"{message}\nfake:   {ours[message]}\nmirage: {expected}");
    }

    private static async Task<SortedDictionary<string, string>> EventsAsync(HttpClient client, Uri api, Func<Uri, Task> registerAsync)
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await registerAsync(receiver.Url);
        using (client)
        {
            var sent = 0;
            async Task SendAsync(string method, string path, string? body = null)
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json") };
                using var response = await client.SendAsync(request);
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
                // Mirage forgets events that still wait when their row is deleted.
                await receiver.WaitForAsync(++sent, TimeSpan.FromSeconds(30));
            }
            const string Row = "smp_cases(ca5e0000-0000-4000-8000-0000000000e1)";
            await SendAsync("POST", "smp_cases", $$"""{"smp_caseid":"{{Row[10..^1]}}","smp_title":"Event","smp_priority":192350001,"smp_AccountId@odata.bind":"/accounts({{North}})"}""");
            await SendAsync("PATCH", $"{Row}?tag=mine", """{"smp_title":"Changed"}""");
            await SendAsync("POST", $"{Row}/smp_case_smp_tag/$ref", $$"""{"@odata.id":"{{api}}smp_tags(7a600000-0000-4000-8000-000000000001)"}""");
            await SendAsync("DELETE", $"{Row}/smp_case_smp_tag(7a600000-0000-4000-8000-000000000001)/$ref");
            await SendAsync("DELETE", Row);
        }
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var request in receiver.Requests)
            result[request.Headers["x-ms-dynamics-request-name"]] = $"{request.Headers["x-ms-dynamics-entity-name"]} {Fields(JsonNode.Parse(request.Text)!)}";
        return result;
    }

    /// <summary>Field names and kinds of values. Lists of key and value become objects. Left out is what only Mirage adds: the parent context, the image that
    /// repeats the name of the row, formatted values and three technical variables. Portaqor uses none of them.</summary>
    private static string Fields(JsonNode? node) => node switch
    {
        JsonArray list when list.Count > 0 && list[0] is JsonObject first && first.ContainsKey("key") => $"{{{string.Join(", ",
            list.Where(p => (string?)p!["key"] is not ("AcceptLang" or "ChangedEntityTypes" or "DefaultsAddedFlag")).OrderBy(p => (string?)p!["key"], StringComparer.Ordinal).Select(p => $"{p!["key"]}={Fields(p["value"])}"))}}}",
        JsonArray list => $"[{string.Join(", ", list.Select(Fields))}]",
        JsonObject json => $"{{{string.Join(", ", json.Where(p => p.Key is not ("ParentContext" or "FormattedValues" or "PreEntityImages" or "PostEntityImages" or "InitiatingUserAgent" or "InitiatingUserAzureActiveDirectoryObjectId" or "UserAzureActiveDirectoryObjectId"))
            .OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={Fields(p.Value)}"))}}}",
        null => "null",
        JsonValue value when value.TryGetValue<string>(out var text) => text.StartsWith("/Date(", StringComparison.Ordinal) ? "date" : Guid.TryParse(text, out var id) ? id == Guid.Empty ? "no ID" : "ID" : text,
        _ => node.ToJsonString(),
    };

    private static async Task<Guid> StaffAsync(MirageEnvironment environment)
    {
        using var client = environment.Client();
        var users = JsonNode.Parse(await client.GetStringAsync($"systemusers?$select=systemuserid&$filter=azureactivedirectoryobjectid eq {environment.Main.Staff["admin"]}"))!;
        return Guid.Parse((string)users["value"]![0]!["systemuserid"]!);
    }

    // IDs of the sample and of this file are compared, all others are only recognized as IDs.
    private static HashSet<string> KnownIds() => ["ca5e0000", "0a000000", "0c000000", "40de0000", "1a907000", "7a600000", "07e00000"];

    /// <summary>One of the two servers, with the values that later requests need.</summary>
    private sealed partial class Side(Func<string, HttpClient> connect, Uri api, Guid staff) : IDisposable
    {
        private readonly Dictionary<string, HttpClient> _clients = [];
        private readonly Dictionary<string, string> _values = new() { ["api"] = api.ToString(), ["staff"] = staff.ToString() };

        private string Fill(string text) => Placeholder().Replace(text, m => _values.GetValueOrDefault(m.Groups[1].Value, m.Value));

        public async Task<string> SendAsync(Case request, HashSet<string> known)
        {
            // Placeholders in an address arrive encoded.
            var path = EncodedPlaceholder().Replace(Fill(request.Path), m => Uri.EscapeDataString(_values.GetValueOrDefault(m.Groups[1].Value, m.Value)));
            using var message = new HttpRequestMessage(new HttpMethod(request.Method), new Uri(api, path));
            if (request.Body is not null)
            {
                message.Content = new StringContent(Fill(request.Body), Encoding.UTF8);
                message.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(request.Path == "$batch" ? "multipart/mixed; boundary=b" : "application/json");
            }
            if (request.Prefer is not null) message.Headers.TryAddWithoutValidation("Prefer", request.Prefer);
            foreach (var (name, value) in request.Headers) message.Headers.TryAddWithoutValidation(name, Fill(value));
            if (!_clients.TryGetValue(request.Identity, out var client))
                _clients[request.Identity] = client = request.Identity.Length == 0 ? new HttpClient() : connect(request.Identity);
            using var response = await client.SendAsync(message);
            var body = await response.Content.ReadAsStringAsync();
            var type = response.Content.Headers.ContentType?.MediaType;
            if (response.Headers.ETag is { } tag) _values["etag"] = tag.ToString();
            if (type == "multipart/mixed") body = string.Join(" ## ", Inner(body, known));
            else if (type == "application/json") body = Json(body, known);
            else if (type != "text/plain") body = "";
            return $"{(int)response.StatusCode} {(body.Length == 0 ? "" : type)} {body.Trim('\uFEFF')}{(response.Headers.Contains("OData-EntityId") ? " +address" : "")}";
        }

        private IEnumerable<string> Inner(string body, HashSet<string> known)
        {
            foreach (Match part in InnerResponse().Matches(body))
            {
                var json = part.Groups[2].Value.Trim();
                yield return $"{part.Groups[1].Value} {(json.StartsWith('{') ? Json(json, known) : json)}";
            }
        }

        private string Json(string text, HashSet<string> known)
        {
            var json = JsonNode.Parse(text)!.AsObject();
            foreach (var (name, key) in new[] { ("@odata.nextLink", "next"), ("@odata.deltaLink", "delta"), ("FileContinuationToken", "file") })
                if ((string?)json[name] is { } value) _values[key] = value;
            if ((string?)json["@Microsoft.Dynamics.CRM.fetchxmlpagingcookie"] is { } cookie)
            {
                var inner = Uri.UnescapeDataString(Uri.UnescapeDataString(CookieText().Match(cookie).Groups[1].Value));
                _values["cookie"] = System.Security.SecurityElement.Escape(inner)!;
                json["@Microsoft.Dynamics.CRM.fetchxmlpagingcookie"] = inner;
            }
            return Normal(json, known).ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }

        /// <summary>Removes what two servers cannot have in common: versions, new IDs, times, addresses and the wording of messages.</summary>
        private static JsonObject Normal(JsonObject json, HashSet<string> known)
        {
            if (json["error"] is JsonObject error) return new JsonObject { ["error"] = ((string)error["code"]!).ToLowerInvariant() };
            var result = new JsonObject();
            foreach (var (name, value) in json.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                // The last group is a trace of the join that Mirage uses for the roles of a user.
                if (Ignored.Contains(name) || name.StartsWith("su_x002e_", StringComparison.Ordinal) || name.StartsWith("ownerid", StringComparison.Ordinal) || name.StartsWith("_organizationid_value", StringComparison.Ordinal)) continue;
                result[name] = value switch
                {
                    _ when name.EndsWith("@odata.etag", StringComparison.Ordinal) || name is "@odata.nextLink" or "@odata.deltaLink" or "FileContinuationToken" => "present",
                    JsonObject inner => Normal(inner, known),
                    JsonArray list => new JsonArray([.. list.Select(item => item is JsonObject inner ? Normal(inner, known) : Plain(item, known))]),
                    _ => Plain(value, known),
                };
            }
            return result;
        }

        private static JsonNode? Plain(JsonNode? value, HashSet<string> known) =>
            // 1.24 and 1.2400000000 are the same number.
            value?.GetValueKind() == JsonValueKind.Number ? JsonValue.Create(value.GetValue<decimal>() / 1.000000000000000000000000m)
            : value is JsonValue text && text.TryGetValue<string>(out var s) && Guid.TryParse(s, out _) && !known.Contains(s[..8]) ? "an ID" : value?.DeepClone();

        private static readonly HashSet<string> Ignored =
            ["@odata.context", "MetadataId", "@Microsoft.Dynamics.CRM.globalmetadataversion", "SerializedException", "SerializedEntity", "HasChanged"];

        [GeneratedRegex(@"\{(\w+)\}")]
        private static partial Regex Placeholder();

        [GeneratedRegex(@"%7B(\w+)%7D")]
        private static partial Regex EncodedPlaceholder();

        [GeneratedRegex("pagingcookie=\"([^\"]*)\"")]
        private static partial Regex CookieText();

        [GeneratedRegex(@"HTTP/1\.1 (\d+)[^\r]*\r\n(?:[^\r]+\r\n)*\r\n(.*?)(?=\r\n--)", RegexOptions.Singleline)]
        private static partial Regex InnerResponse();

        public void Dispose()
        {
            foreach (var client in _clients.Values) client.Dispose();
        }
    }
}
