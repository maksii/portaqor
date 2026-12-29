using Portaqor.Configuration;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;
using static Portaqor.Threshold.RowPredicate;

namespace Portaqor.Tests.Threshold;

/// <summary>What of a stored record filter is understood. Everything else refuses the whole filter.</summary>
public sealed class RecordFilterParserTests
{
    private static readonly Guid User = Guid.CreateVersion7();

    private const string OfContact = """<link-entity name="powerpagesusermapping" from="contact" to="contactid" link-type="inner"><filter><condition attribute="systemuser" operator="eq-userid"/></filter></link-entity>""";

    private const string Mine = $"""<link-entity name="contact" from="contactid" to="customerid" link-type="any">{OfContact}</link-entity>""";

    private static readonly EnvironmentRuntime Environment = TestModel.Create().Sites!.Environments[0];

    private static async Task<(RowPredicate? Where, string? Fault)> ParseAsync(string? text, string table = "case", Guid? user = null)
    {
        var catalog = new Catalog();
        var info = (await catalog.FindAsync(Environment, table, TestContext.Current.CancellationToken))!;
        return await new RecordFilterParser(catalog).ParseAsync(Environment, info, user ?? User, text, TestContext.Current.CancellationToken);
    }

    private static string Fetch(string body, string table = "case") => $"""<fetch mapping="logical"><entity name="{table}">{body}</entity></fetch>""";

    private static string Filtered(string body, string table = "case") => Fetch($"""<filter type="and">{body}</filter>""", table);

    private static RowPredicate Contact => Related("contact", "contactid", "customerid", Related("powerpagesusermapping", "contact", "contactid", Equal("systemuser", User)));

    private static async Task IsAsync(RowPredicate expected, string text, string table = "case")
    {
        var (where, fault) = await ParseAsync(text, table);
        Assert.Null(fault);
        Assert.Equal(expected.Key, where!.Key);
    }

    private static async Task IsRefusedAsync(string? text, string reason, string table = "case")
    {
        var (where, fault) = await ParseAsync(text, table);
        Assert.Null(where);
        Assert.Contains(reason, fault, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_forms_that_portals_write_are_read_with_the_user_put_in()
    {
        await IsAsync(Everything, """<fetch mapping="logical"><entity name="case" /></fetch>""");
        await IsAsync(Contact, Fetch($"""<filter type="and"><filter type="or">{Mine}</filter></filter>"""));
        await IsAsync(
            Related("account", "accountid", "accountid", Related("powerpagesusermapping", "parentcustomerid", "accountid", Equal("systemuser", User))),
            Filtered("""<link-entity name="account" from="accountid" to="accountid" link-type="any"><link-entity name="powerpagesusermapping" from="parentcustomerid" to="accountid" link-type="inner"><filter><condition attribute="systemuser" operator="eq-userid"/></filter></link-entity></link-entity>"""));
        // The contact table itself.
        await IsAsync(
            Related("powerpagesusermapping", "contact", "contactid", Equal("systemuser", User)),
            Filtered("""<link-entity name="powerpagesusermapping" from="contact" to="contactid" link-type="any"><filter><condition attribute="systemuser" operator="eq-userid"/></filter></link-entity>""", "contact"), "contact");
        // A child of a row of the contact, and one below a parent with Global scope, which only has to exist.
        await IsAsync(
            Related("case", "caseid", "caseid", Related("contact", "contactid", "customerid", Related("powerpagesusermapping", "contact", "contactid", Equal("systemuser", User)))),
            Filtered($"""<link-entity name="case" from="caseid" to="caseid" link-type="any"><link-entity name="contact" from="contactid" to="customerid" link-type="inner">{OfContact}</link-entity></link-entity>""", "child"), "child");
        await IsAsync(Related("case", "caseid", "caseid", Everything), Filtered("""<link-entity name="case" from="caseid" to="caseid" link-type="any"/>""", "child"), "child");
        // Many-to-many. The mark of the table in between says nothing about the rows.
        foreach (var mark in (string[])["visible=\"false\" intersect=\"true\"", "intersect=\"false\"", ""])
        {
            await IsAsync(
                Related("link", "caseid", "caseid", Related("contact", "contactid", "contactid", Related("powerpagesusermapping", "contact", "contactid", Equal("systemuser", User)))),
                Filtered($"""<link-entity name="link" from="caseid" to="caseid" link-type="any" {mark}><link-entity name="contact" from="contactid" to="contactid" link-type="inner">{OfContact}</link-entity></link-entity>"""));
        }
    }

    [Fact]
    public async Task Parents_of_parents_and_many_to_many_parents_are_read()
    {
        const string ofAccount = """<link-entity name="account" from="accountid" to="accountid" link-type="inner"><link-entity name="powerpagesusermapping" from="parentcustomerid" to="accountid" link-type="inner"><filter><condition attribute="systemuser" operator="eq-userid"/></filter></link-entity></link-entity>""";
        const string ofPerson = $"""<link-entity name="contact" from="contactid" to="customerid" link-type="inner">{OfContact}</link-entity>""";
        var account = Related("account", "accountid", "accountid", Related("powerpagesusermapping", "parentcustomerid", "accountid", Equal("systemuser", User)));
        static string Case(string type, string body) => $"""<link-entity name="case" from="caseid" to="caseid" link-type="{type}">{body}</link-entity>""";
        static string Child(string body) => $"""<link-entity name="child" from="childid" to="childid" link-type="any">{body}</link-entity>""";
        static string Tagged(string type, string body) =>
            $"""<link-entity name="casetag" from="tagid" to="tagid" link-type="{type}" visible="false" intersect="true">{Case("inner", body)}</link-entity>""";
        // A portal writes the same branch once more for each level.
        static string Again(string branch, int times) => Fetch($"""<filter type="and"><filter type="or">{string.Concat(Enumerable.Repeat(branch, times))}</filter></filter>""", "{0}");
        static string About(string table, string text) => text.Replace("{0}", table, StringComparison.Ordinal);
        static RowPredicate TagOf(RowPredicate of) => Related("casetag", "tagid", "tagid", Related("case", "caseid", "caseid", of));

        await IsAsync(Related("case", "caseid", "caseid", account), About("child", Again(Case("any", ofAccount), 2)), "child");
        await IsAsync(Related("child", "childid", "childid", Related("case", "caseid", "caseid", Contact)), About("grandchild", Again(Child(Case("inner", ofPerson)), 3)), "grandchild");
        await IsAsync(Related("child", "childid", "childid", Related("case", "caseid", "caseid", Everything)), About("grandchild", Again(Child(Case("inner", "")), 3)), "grandchild");
        await IsAsync(TagOf(Contact), About("tag", Again(Tagged("any", ofPerson), 2)), "tag");
        await IsAsync(TagOf(Everything), About("tag", Again(Tagged("any", ""), 2)), "tag");
        await IsAsync(
            Related("tag", "tagid", "tagid", TagOf(Contact)),
            About("tagpart", Again($"""<link-entity name="tag" from="tagid" to="tagid" link-type="any">{Tagged("inner", ofPerson)}</link-entity>""", 3)), "tagpart");
    }

    [Fact]
    public async Task The_plain_comparisons_of_a_Custom_permission_are_read()
    {
        await IsAsync(Equal("choice", 2), Filtered("""<condition attribute="choice" operator="eq" value="2"/>"""));
        await IsAsync(Equal("title", "a"), Filtered("""<condition attribute="title" operator="eq" value="a"/>"""));
        await IsAsync(Equal("flag", true), Filtered("""<condition attribute="flag" operator="eq" value="1"/>"""));
        await IsAsync(Equal("customerid", User), Filtered($"""<condition attribute="customerid" operator="eq" value="{User}"/>"""));
        await IsAsync(In("choice", [1, 2]), Filtered("""<condition attribute="choice" operator="in"><value>1</value><value>2</value></condition>"""));
        await IsAsync(AnyOf(IsNull("title"), IsNotNull("flag")), Fetch("""<filter type="or"><condition attribute="title" operator="null"/><condition attribute="flag" operator="not-null"/></filter>"""));
        var (where, fault) = await ParseAsync(Filtered("""<condition attribute="number" operator="ge" value="5"/><condition attribute="number" operator="lt" value="9"/>"""));
        Assert.Null(fault);
        Assert.IsType<And>(where);
    }

    [Theory]
    [InlineData("ne")]
    [InlineData("not-in")]
    [InlineData("eq-userteams")]
    [InlineData("eq-useroruserteams")]
    [InlineData("eq-businessid")]
    [InlineData("eq-userid")]
    [InlineData("like")]
    [InlineData("today")]
    [InlineData("EQ")]
    [InlineData("")]
    public async Task An_unknown_operator_refuses(string @operator) =>
        await IsRefusedAsync(Filtered($"""{Mine}<condition attribute="choice" operator="{@operator}" value="2"/>"""), @operator.Length == 0 ? "unknown form" : "not known");

    [Theory]
    [InlineData("""<condition attribute="secret" operator="eq" value="2"/>""", "no column")]
    [InlineData("""<condition attribute="photo" operator="not-null"/>""", "no column")]
    [InlineData("""<condition attribute="title" operator="lt" value="2"/>""", "only known for numbers")]
    [InlineData("""<condition attribute="when" operator="eq" value="2026-01-01"/>""", "cannot be understood")]
    [InlineData("""<condition attribute="customerid" operator="eq" value="me"/>""", "cannot be understood")]
    [InlineData("""<condition attribute="choice" operator="eq" value="1 or 1=1"/>""", "cannot be understood")]
    [InlineData("""<condition attribute="flag" operator="eq" value="true"/>""", "cannot be understood")]
    [InlineData("""<condition attribute="choice" operator="eq"/>""", "takes one value")]
    [InlineData("""<condition attribute="choice" operator="null" value="1"/>""", "takes no value")]
    [InlineData("""<condition attribute="choice" operator="in"/>""", "1 to 900")]
    [InlineData("""<condition attribute="choice" operator="in"><other>1</other></condition>""", "stands where")]
    [InlineData("""<condition attribute="choice" operator="in"><value><value>1</value></value></condition>""", "only text")]
    [InlineData("""<condition entityname="account" attribute="choice" operator="eq" value="1"/>""", "not known")]
    [InlineData("""<condition attribute="choice" valueof="number" operator="eq"/>""", "not known")]
    [InlineData("""<condition operator="eq" value="1"/>""", "lacks 'attribute'")]
    public async Task An_unknown_condition_refuses(string condition, string reason) => await IsRefusedAsync(Filtered(condition), reason);

    /// <summary>A part that says nothing must never stand for "every row".</summary>
    [Theory]
    [InlineData("""<filter type="or"/>""", "empty <filter>")]
    [InlineData("""<filter type="and"></filter>""", "empty <filter>")]
    [InlineData("""<filter/>""", "empty <filter>")]
    [InlineData("""<filter type="and"><filter type="or"/></filter>""", "empty <filter>")]
    [InlineData("""<filter type="not"><condition attribute="choice" operator="eq" value="1"/></filter>""", "filter type")]
    [InlineData("""<filter type="and" isquickfindfields="true"><condition attribute="choice" operator="eq" value="1"/></filter>""", "not known")]
    public async Task An_empty_or_unknown_filter_refuses(string filter, string reason) => await IsRefusedAsync(Fetch(filter), reason);

    [Theory]
    [InlineData("not any")]
    [InlineData("all")]
    [InlineData("not all")]
    [InlineData("exists")]
    [InlineData("outer")]
    [InlineData("inner")]
    public async Task A_link_type_that_turns_or_loosens_the_meaning_refuses(string type) =>
        await IsRefusedAsync(Filtered($"""<link-entity name="contact" from="contactid" to="customerid" link-type="{type}">{OfContact}</link-entity>"""), "link-type");

    [Theory]
    [InlineData("""<link-entity name="contact" from="contactid" to="customerid">OWN</link-entity>""", "lacks 'link-type'")]
    [InlineData("""<link-entity name="contact" from="contactid" to="customerid" link-type="any"><link-entity name="powerpagesusermapping" from="contact" to="contactid" link-type="any"><filter><condition attribute="systemuser" operator="eq-userid"/></filter></link-entity></link-entity>""", "link-type")]
    [InlineData("""<link-entity name="ghost" from="ghostid" to="customerid" link-type="any"/>""", "does not exist")]
    [InlineData("""<link-entity name="contact" from="fullname" to="customerid" link-type="any">OWN</link-entity>""", "no ID column")]
    [InlineData("""<link-entity name="contact" from="contactid" to="title" link-type="any">OWN</link-entity>""", "no ID column")]
    [InlineData("""<link-entity name="contact" from="contactid" to="customerid" link-type="any" alias="c">OWN</link-entity>""", "not known")]
    [InlineData("""<link-entity name="contact" from="contactid" to="customerid" link-type="any" intersect="maybe">OWN</link-entity>""", "unknown value")]
    [InlineData("""<link-entity name="contact" from="contactid" to="customerid" link-type="any" visible="true">OWN</link-entity>""", "unknown value")]
    [InlineData("""<link-entity name="contact" from="contactid" to="customerid" link-type="any"><attribute name="fullname"/></link-entity>""", "stands where")]
    public async Task An_unknown_link_refuses(string link, string reason) => await IsRefusedAsync(Filtered(link.Replace("OWN", OfContact, StringComparison.Ordinal)), reason);

    /// <summary>The link to the mapping is the only thing that says who asks, so nothing about it is taken on trust.</summary>
    [Theory]
    [InlineData("""<filter><condition attribute="systemuser" operator="eq" value="01900000-0000-7000-8000-000000000001"/></filter>""", "'value'")]
    [InlineData("""<filter><condition attribute="systemuser" operator="not-null"/></filter>""", "powerpagesusermapping")]
    [InlineData("""<filter><condition attribute="contact" operator="eq-userid"/></filter>""", "powerpagesusermapping")]
    [InlineData("""<filter type="or"><condition attribute="systemuser" operator="eq-userid"/><condition attribute="systemuser" operator="not-null"/></filter>""", "powerpagesusermapping")]
    [InlineData("""<filter><condition attribute="systemuser" operator="eq-userid"/></filter><filter><condition attribute="systemuser" operator="not-null"/></filter>""", "powerpagesusermapping")]
    [InlineData("""<filter><condition attribute="systemuser" operator="eq-userid" value="x"/></filter>""", "'value'")]
    [InlineData("", "powerpagesusermapping")]
    public async Task Another_condition_on_the_mapping_refuses(string inside, string reason) => await IsRefusedAsync(
        Filtered($"""<link-entity name="contact" from="contactid" to="customerid" link-type="any"><link-entity name="powerpagesusermapping" from="contact" to="contactid" link-type="inner">{inside}</link-entity></link-entity>"""),
        reason);

    [Theory]
    [InlineData("""<link-entity name="powerpagesusermapping" from="contact" to="customerid" link-type="any">""", "case")]
    [InlineData("""<link-entity name="powerpagesusermapping" from="systemuser" to="contactid" link-type="any">""", "contact")]
    [InlineData("""<link-entity name="powerpagesusermapping" from="parentcustomerid" to="contactid" link-type="any">""", "contact")]
    public async Task A_link_to_the_mapping_from_elsewhere_refuses(string start, string table) => await IsRefusedAsync(
        Filtered($"""{start}<filter><condition attribute="systemuser" operator="eq-userid"/></filter></link-entity>""", table), "neither", table);

    [Theory]
    [InlineData(null, "empty")]
    [InlineData("  ", "empty")]
    [InlineData("<fetch>", "not XML")]
    [InlineData("""<!DOCTYPE fetch [<!ENTITY a "case">]><fetch><entity name="&a;"/></fetch>""", "not XML")]
    [InlineData("""<!DOCTYPE fetch SYSTEM "http://dataverse.invalid/x.dtd"><fetch><entity name="case"/></fetch>""", "not XML")]
    [InlineData("""<fetch><entity name="&a;"/></fetch>""", "not XML")]
    [InlineData("<fetch/>", "exactly one")]
    [InlineData("""<fetch><entity name="case"/><entity name="case"/></fetch>""", "exactly one")]
    [InlineData("""<fetch><entity name="account"/></fetch>""", "not about")]
    [InlineData("""<fetch top="1"><entity name="case"/></fetch>""", "not known")]
    [InlineData("""<fetch mapping="internal"><entity name="case"/></fetch>""", "not 'logical'")]
    [InlineData("""<fetch><entity name="case"><order attribute="title"/></entity></fetch>""", "stands where")]
    [InlineData("""<fetch><entity name="case"><!-- all --></entity></fetch>""", "not an element")]
    [InlineData("""<fetch><entity name="case">all</entity></fetch>""", "not an element")]
    [InlineData("""<?all rows?><fetch><entity name="case"/></fetch>""", "beside")]
    [InlineData("""<x:fetch xmlns:x="urn:x"><x:entity name="case"/></x:fetch>""", "stands where")]
    public async Task Another_document_refuses(string? text, string reason) => await IsRefusedAsync(text, reason);

    [Fact]
    public async Task A_very_large_or_deep_filter_refuses()
    {
        static string Condition(int i) => $"""<condition attribute="choice" operator="eq" value="{i}"/>""";
        await IsRefusedAsync(Filtered(string.Concat(Enumerable.Range(0, 501).Select(Condition))), "conditions and links");
        await IsRefusedAsync(Filtered(new string(' ', RecordFilterParser.MostCharacters) + Condition(1)), "not XML");
        await IsRefusedAsync(Fetch(string.Concat(Enumerable.Repeat("<filter>", 30)) + Condition(1) + string.Concat(Enumerable.Repeat("</filter>", 30))), "deeper");
        await IsRefusedAsync(Filtered($"""<condition attribute="choice" operator="in">{string.Concat(Enumerable.Range(0, 901).Select(i => $"<value>{i}</value>"))}</condition>"""), "1 to 900");
    }

    [Fact]
    public async Task Without_a_user_nothing_is_read()
    {
        var (where, fault) = await ParseAsync(Fetch($"""<filter>{Mine}</filter>"""), user: Guid.Empty);
        Assert.Null(where);
        Assert.Contains("no user", fault, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_shared_filter_of_activities_is_read_for_one_activity_table()
    {
        // As a portal wrote it for one role with permissions on tasks and emails (contact access).
        static string About(int kind) => $"""<filter type="and"><condition attribute="activitytypecode" operator="eq" value="{kind}"/>{Mine}</filter>""";
        var both = Fetch($"""<filter type="and"><filter type="or">{About(4212)}{About(4202)}</filter></filter>""", "activitypointer");

        await IsAsync(Contact, both, "task");
        await IsAsync(Contact, both, "email");
        await IsAsync(Nothing, both, "phonecall");
        // A table that is no activity has no business with it.
        await IsRefusedAsync(both, "it is about 'activitypointer'");
        foreach (var condition in (string[])[
            """<condition attribute="activitytypecode" operator="ne" value="4212"/>""",
            """<condition attribute="activitytypecode" operator="eq" value="task"/>""",
            """<condition attribute="activitytypecode" operator="eq"/>""",
            """<condition attribute="activitytypecode" operator="in"><value>4212</value></condition>"""])
            await IsRefusedAsync(Filtered(condition, "activitypointer"), "kind of an activity", "task");
    }

    private sealed class Catalog : ITableCatalog
    {
        private static readonly Dictionary<string, TableInfo> Tables = new[]
        {
            AfterImageTests.Table("case", ("accountid", ColumnKind.Lookup, ["account"]), ("customerid", ColumnKind.Lookup, ["contact"]), ("title", ColumnKind.Text, []),
                ("choice", ColumnKind.Choice, []), ("flag", ColumnKind.YesNo, []), ("number", ColumnKind.Number, []), ("when", ColumnKind.Time, []), ("photo", ColumnKind.Other, [])),
            AfterImageTests.Table("account"),
            Activity("task", 4212), Activity("email", 4202), Activity("phonecall", 4210),
            AfterImageTests.Table("contact", ("parentcustomerid", ColumnKind.Lookup, ["account"]), ("fullname", ColumnKind.Text, [])),
            AfterImageTests.Table("child", ("caseid", ColumnKind.Lookup, ["case"])),
            AfterImageTests.Table("grandchild", ("childid", ColumnKind.Lookup, ["child"])),
            AfterImageTests.Table("tag"),
            AfterImageTests.Table("tagpart", ("tagid", ColumnKind.Lookup, ["tag"])),
            AfterImageTests.Table("casetag", ("caseid", ColumnKind.Id, []), ("tagid", ColumnKind.Id, [])),
            AfterImageTests.Table("link", ("caseid", ColumnKind.Id, []), ("contactid", ColumnKind.Id, [])),
            AfterImageTests.Table("powerpagesusermapping", ("contact", ColumnKind.Lookup, ["contact"]), ("systemuser", ColumnKind.Lookup, ["systemuser"]), ("parentcustomerid", ColumnKind.Lookup, ["account"])),
        }.ToDictionary(table => table.Name);

        private static TableInfo Activity(string name, int code) =>
            AfterImageTests.Table(name, ("customerid", ColumnKind.Lookup, ["contact"])) with { IsActivity = true, TypeCode = code };

        public ValueTask<TableInfo?> FindAsync(EnvironmentRuntime environment, string table, CancellationToken cancellationToken) => new(Tables.GetValueOrDefault(table));
    }
}
