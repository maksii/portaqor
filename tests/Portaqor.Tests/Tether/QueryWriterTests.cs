using System.Xml.Linq;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.Tests.Tether;

/// <summary>The text of a query is read back with another XML parser.</summary>
public sealed class QueryWriterTests
{
    private static readonly QueryPage First = new(50);

    private static XElement Write(FetchTable query, RowPredicate where, QueryPage? page = null) =>
        XElement.Parse(QueryWriter.Write(query, "smp_caseid", where, page ?? First), LoadOptions.PreserveWhitespace);

    private static FetchTable Parse(string content) => TestFetch.Parse($"<fetch><entity name='smp_case'>{content}</entity></fetch>");

    private static string Text(XElement element) => element.ToString(SaveOptions.DisableFormatting).Replace('"', '\'');

    [Fact]
    public void No_value_leaves_its_attribute()
    {
        var random = new Random(4711);
        const string Alphabet = "<>&\"' \t\r\n/=!-[]?%_*\u00e4\u96ea abc";
        for (var i = 0; i < 2000; i++)
        {
            var value = string.Concat(Enumerable.Range(0, random.Next(1, 30)).Select(_ => Alphabet[random.Next(Alphabet.Length)])) + (i % 7 == 0 ? "\U0001F600" : "");
            var cookie = $"<cookie page=\"{value.Replace("\"", "&quot;", StringComparison.Ordinal)}\"/>";
            var written = Write(
                FetchQuery.From("smp_case").Where("smp_title", Comparison.Equal, value).Where("smp_kind", Comparison.In, value, "other").Root,
                RowPredicate.AnyOf(RowPredicate.Equal("smp_owner", value), RowPredicate.In("smp_owner", [value, "x"])), new QueryPage(50, 2, cookie));

            Assert.Equal(cookie, written.Attribute("paging-cookie")!.Value);
            Assert.Equal([value, value], written.Descendants("condition").Attributes("value").Select(attribute => attribute.Value));
            Assert.Equal([value, "other", value, "x"], written.Descendants("value").Select(element => element.Value));
            Assert.Equal(["fetch", "entity", "attribute", "filter", "filter", "condition", "filter", "condition", "value", "value", "filter", "condition", "condition", "value", "value", "order"], written.DescendantsAndSelf().Select(element => element.Name.LocalName));
        }
    }

    [Fact]
    public void The_permission_stands_beside_the_filters_of_the_consumer()
    {
        var query = Parse("<filter type='or'><condition attribute='a' operator='eq' value='1'/><condition attribute='b' operator='null'/></filter><filter><condition attribute='c' operator='eq' value='2'/></filter>");

        Assert.Equal(
            "<fetch count='50' page='1'><entity name='smp_case'><attribute name='smp_caseid' /><filter type='and'>"
            + "<filter type='or'><condition attribute='a' operator='eq' value='1' /><condition attribute='b' operator='null' /></filter>"
            + "<filter type='and'><condition attribute='c' operator='eq' value='2' /></filter>"
            + "<filter type='or'><condition attribute='x' operator='eq' value='3' /><condition attribute='y' operator='not-null' /></filter>"
            + "</filter><order attribute='smp_caseid' /></entity></fetch>",
            Text(Write(query, RowPredicate.AnyOf(RowPredicate.Equal("x", 3), RowPredicate.IsNotNull("y")))));

        // No restriction writes no filter, because Dataverse reads an empty one as "every row".
        Assert.Empty(Write(Parse("<attribute name='smp_title'/>"), RowPredicate.Everything).Descendants("filter"));
        Assert.Throws<InvalidOperationException>(() => Write(Parse(""), RowPredicate.Nothing));
        Assert.Throws<InvalidOperationException>(() => Write(Parse("") with { Filters = [new FetchFilter(true, [])] }, RowPredicate.Everything));
    }

    [Fact]
    public void Related_rows_become_joins_inside_the_filter()
    {
        var contact = Guid.Parse("10000000-0000-0000-0000-000000000001");
        var where = RowPredicate.AnyOf(
            RowPredicate.Related("account", "accountid", "smp_accountid", RowPredicate.Related("contact", "parentcustomerid", "accountid", RowPredicate.Equal("contactid", contact))),
            RowPredicate.Related("contact", "contactid", "smp_caseid", RowPredicate.Equal("statecode", 0), new Intersect("smp_follower", "smp_caseid", "contactid")),
            // The hidden table knows the ID, so the table behind it is not needed.
            RowPredicate.Related("contact", "contactid", "smp_caseid", RowPredicate.Equal("contactid", contact), new Intersect("smp_follower", "smp_caseid", "contactid")));

        Assert.Equal(
            "<filter type='or'>"
            + "<link-entity name='account' from='accountid' to='smp_accountid' link-type='any'><filter type='and'>"
            + "<link-entity name='contact' from='parentcustomerid' to='accountid' link-type='any'><filter type='and'><condition attribute='contactid' operator='eq' value='10000000-0000-0000-0000-000000000001' /></filter></link-entity>"
            + "</filter></link-entity>"
            + "<link-entity name='smp_follower' from='smp_caseid' to='smp_caseid' link-type='any'><filter type='and'>"
            + "<link-entity name='contact' from='contactid' to='contactid' link-type='any'><filter type='and'><condition attribute='statecode' operator='eq' value='0' /></filter></link-entity>"
            + "</filter></link-entity>"
            + "<link-entity name='smp_follower' from='smp_caseid' to='smp_caseid' link-type='any'><filter type='and'><condition attribute='contactid' operator='eq' value='10000000-0000-0000-0000-000000000001' /></filter></link-entity>"
            + "</filter>",
            Text(Write(Parse(""), where).Element("entity")!.Element("filter")!));
    }

    [Fact]
    public void The_limits_of_Dataverse_are_counted_over_both_parts()
    {
        var joins = string.Concat(Enumerable.Range(0, 10).Select(i => $"<link-entity name='account' from='accountid' to='smp_accountid' alias='a{i}'><attribute name='name'/></link-entity>"));
        Assert.Equal(15, Write(Parse(joins), Links(5)).Descendants("link-entity").Count());
        Assert.Contains("16 joins", Assert.Throws<PortaqorException>(() => Write(Parse(joins), Links(6))).Message, StringComparison.Ordinal);

        // Conditions and joins count together.
        var conditions = $"<filter>{string.Concat(Enumerable.Repeat("<condition attribute='a' operator='null'/>", 300))}</filter>";
        Assert.Equal(200, Write(Parse(conditions), Compares(200)).Descendants("filter").Last().Elements("condition").Count());
        Assert.Contains("501 conditions", Assert.Throws<PortaqorException>(() => Write(Parse(conditions), Compares(201))).Message, StringComparison.Ordinal);
        Assert.Contains("501 conditions", Assert.Throws<PortaqorException>(() => Write(Parse(conditions + joins), Compares(191))).Message, StringComparison.Ordinal);

        Assert.Equal(900, Write(Parse(""), Values(900)).Descendants("value").Count());
        Assert.Contains("900 values", Assert.Throws<PortaqorException>(() => Write(Parse(""), Values(901))).Message, StringComparison.Ordinal);
        Assert.All((int[])[0, 301], count => Assert.Throws<ArgumentException>(() => QueryWriter.WriteHierarchy("account", "accountid", [.. Enumerable.Range(0, count).Select(_ => Guid.NewGuid())], First)));

        static RowPredicate Links(int count) => RowPredicate.AnyOf(Enumerable.Range(0, count).Select(i => RowPredicate.Related("account", "accountid", "smp_accountid", RowPredicate.Equal("name", $"{i}"))));
        static RowPredicate Compares(int count) => RowPredicate.AnyOf(Enumerable.Range(0, count).Select(i => RowPredicate.Equal("smp_priority", i)));
        static RowPredicate Values(int count) => RowPredicate.In("smp_priority", [.. Enumerable.Range(0, count).Select(i => (object)i)]);
    }

    [Fact]
    public void Every_order_ends_with_the_primary_key()
    {
        Assert.Equal(["smp_caseid"], Orders(FetchQuery.From("smp_case")));
        Assert.Equal(["smp_priority desc", "smp_caseid"], Orders(FetchQuery.From("smp_case").OrderBy("smp_priority", descending: true)));
        Assert.Equal(["smp_caseid desc"], Orders(FetchQuery.From("smp_case").OrderBy("smp_caseid", descending: true)));

        static IEnumerable<string> Orders(FetchQuery query) =>
            Write(query.Root, RowPredicate.Everything).Descendants("order").Select(order => $"{order.Attribute("attribute")!.Value}{(order.Attribute("descending")?.Value == "true" ? " desc" : "")}");
    }

    [Fact]
    public void The_form_for_logs_has_no_value()
    {
        var query = Parse(
            "<filter><condition attribute='smp_title' operator='eq' value='SECRET'/><condition attribute='smp_kind' operator='in'><value>SECRET</value><value>SECRET</value></condition></filter>"
            + "<link-entity name='account' from='accountid' to='smp_accountid' alias='a'><filter><condition attribute='name' operator='like' value='SECRET%'/></filter></link-entity>");
        var where = RowPredicate.AnyOf(RowPredicate.Equal("x", "SECRET"), RowPredicate.In("y", ["SECRET", "SECRET 2"]));

        var text = QueryWriter.Write(query, "smp_caseid", where, new QueryPage(50, 2, "SECRET"), withValues: false);

        Assert.DoesNotContain("SECRET", text, StringComparison.Ordinal);
        Assert.Contains("operator=\"like\" value=\"?\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_question_and_a_hierarchy_have_nothing_beside_them()
    {
        Assert.Throws<InvalidOperationException>(() => QueryWriter.WriteQuestion("account", "accountid", RowPredicate.Everything, "pq_0"));
        var roots = new[] { Guid.Parse("10000000-0000-0000-0000-000000000001"), Guid.Parse("10000000-0000-0000-0000-000000000002") };

        Assert.Equal(
            "<fetch count='500' page='1'><entity name='account'><attribute name='accountid' /><filter type='or'>"
            + "<condition attribute='accountid' operator='eq-or-under' value='10000000-0000-0000-0000-000000000001' /><condition attribute='accountid' operator='eq-or-under' value='10000000-0000-0000-0000-000000000002' />"
            + "</filter><order attribute='accountid' /></entity></fetch>",
            Text(XElement.Parse(QueryWriter.WriteHierarchy("account", "accountid", roots, new QueryPage(500)))));
    }
}

/// <summary>A query from a text that a test puts together.</summary>
internal static class TestFetch
{
    public static FetchTable Parse(string text)
    {
        var xml = new FetchXml(text.Length, 0);
        xml.AppendLiteral(text);
        return FetchQuery.Parse(xml).Root;
    }
}
