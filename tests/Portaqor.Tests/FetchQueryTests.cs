using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.Tests;

public sealed class FetchQueryTests
{
    [Fact]
    public void A_query_is_parsed_into_its_parts()
    {
        var since = new DateTimeOffset(2027, 1, 31, 12, 0, 0, TimeSpan.FromHours(2));
        var query = FetchQuery.Parse($"""
            <!-- a comment -->
            <fetch version="1.0" mapping="logical">
              <entity name="smp_case">
                <attribute name="smp_title" />
                <order attribute="createdon" descending="true" />
                <filter type="or">
                  <condition attribute="createdon" operator="ge" value="{since}" />
                  <filter>
                    <condition attribute="statuscode" operator="in"><value>{Status.Open}</value><value>2</value></condition>
                    <link-entity name="smp_note" from="smp_caseid" to="smp_caseid" link-type="any">
                      <filter><condition attribute="smp_text" operator="not-null" /></filter>
                    </link-entity>
                  </filter>
                </filter>
                <link-entity name="account" from="accountid" to="smp_accountid" alias="acc" link-type="outer"><attribute name="name" /></link-entity>
              </entity>
            </fetch>
            """).Root;

        Assert.Equal(("smp_case", "smp_title", true), (query.Name, query.Columns.Single(), query.Orders.Single().Descending));
        var filter = query.Filters.Single();
        Assert.True(filter.IsOr);
        Assert.Equal("2027-01-31T10:00:00.000Z", filter.Conditions.Single().Values.Single());
        Assert.Equal(["1", "2"], filter.Filters.Single().Conditions.Single().Values);
        Assert.Equal(FetchJoin.Any, filter.Filters.Single().Links.Single().Join);
        Assert.Equal((FetchJoin.Outer, "acc", "name"), (query.Links.Single().Join, query.Links.Single().Alias, query.Links.Single().Columns.Single()));
    }

    [Theory]
    [InlineData("\" operator=\"not-null")]
    [InlineData("x\"/><condition attribute=\"smp_secret\" operator=\"not-null\"/><condition attribute=\"a\" operator=\"eq\" value=\"")]
    [InlineData("</value><value>2")]
    [InlineData("&lt;&amp;")]
    [InlineData("<![CDATA[x]]>")]
    [InlineData("\uE0000\uE001")]
    public void A_hostile_value_stays_a_value(string value)
    {
        var attribute = FetchQuery.Parse($"<fetch><entity name='t'><filter><condition attribute='a' operator='eq' value='{value}'/></filter></entity></fetch>");
        var element = FetchQuery.Parse($"<fetch><entity name='t'><filter><condition attribute='a' operator='in'><value>{value}</value></condition></filter></entity></fetch>");

        Assert.Equal([value], attribute.Root.Filters.Single().Conditions.Single().Values);
        Assert.Equal([value], element.Root.Filters.Single().Conditions.Single().Values);
    }

    [Fact]
    public void A_missing_value_is_no_empty_text()
    {
        string? postcode = null;

        Assert.Equal(ErrorCode.Invalid, Assert.Throws<PortaqorException>(
            () => FetchQuery.Parse($"<fetch><entity name='t'><filter><condition attribute='a' operator='eq' value='{postcode}'/></filter></entity></fetch>")).Code);
        Assert.Equal(ErrorCode.Invalid, Assert.Throws<PortaqorException>(
            () => FetchQuery.Parse($"<fetch><entity name='t'><filter><condition attribute='a' operator='in'><value>x{postcode}</value></condition></filter></entity></fetch>")).Code);
    }

    [Fact]
    public void A_value_is_refused_everywhere_else()
    {
        var name = "smp_title";
        Assert.All(
            (Func<FetchQuery>[])
            [
                () => FetchQuery.Parse($"<fetch><entity name='{name}'/></fetch>"),
                () => FetchQuery.Parse($"<fetch><entity name='t'><attribute name='{name}'/></entity></fetch>"),
                () => FetchQuery.Parse($"<fetch><entity name='t'><order attribute='{name}'/></entity></fetch>"),
                () => FetchQuery.Parse($"<fetch><entity name='t'><filter type='{name}'><condition attribute='a' operator='null'/></filter></entity></fetch>"),
                () => FetchQuery.Parse($"<fetch><entity name='t'><filter><condition attribute='a' operator='{name}' value='1'/></filter></entity></fetch>"),
                () => FetchQuery.Parse($"<fetch><entity name='t'>{name}</entity></fetch>"),
                () => FetchQuery.Parse($"<fetch><entity name='t'><{name}/></entity></fetch>"),
            ],
            parse => Assert.Equal(ErrorCode.Invalid, Assert.Throws<PortaqorException>(parse).Code));
    }

    [Theory]
    [InlineData("<fetch aggregate='true'><entity name='t'/></fetch>")]
    [InlineData("<fetch distinct='true'><entity name='t'/></fetch>")]
    [InlineData("<fetch top='5'><entity name='t'/></fetch>")]
    [InlineData("<fetch count='5' page='2'><entity name='t'/></fetch>")]
    [InlineData("<fetch paging-cookie='x'><entity name='t'/></fetch>")]
    [InlineData("<fetch returntotalrecordcount='true'><entity name='t'/></fetch>")]
    [InlineData("<fetch datasource='bin'><entity name='t'/></fetch>")]
    [InlineData("<fetch><entity name='t'><all-attributes/></entity></fetch>")]
    [InlineData("<fetch><entity name='t'><attribute name='a' aggregate='count' alias='n'/></entity></fetch>")]
    [InlineData("<fetch><entity name='t'><attribute name='a' groupby='true'/></entity></fetch>")]
    [InlineData("<fetch><entity name='t'><attribute name='a' alias='b'/></entity></fetch>")]
    [InlineData("<fetch><entity name='t'><filter><condition attribute='a' operator='eq' valueof='b'/></filter></entity></fetch>")]
    [InlineData("<fetch><entity name='t'><filter/></entity></fetch>")]
    [InlineData("<fetch><entity name='t'/><entity name='u'/></fetch>")]
    [InlineData("<fetch/>")]
    [InlineData("<FETCH><entity name='t'/></FETCH>")]
    [InlineData("<fetch xmlns='urn:x'><entity name='t'/></fetch>")]
    [InlineData("<fetch><entity name='_smp_accountid_value'/></fetch>")]
    [InlineData("<fetch><entity name='T'/></fetch>")]
    [InlineData("not xml")]
    public void Unknown_parts_are_refused(string xml) => Refused(xml);

    [Theory]
    [InlineData("eq-userid")]
    [InlineData("eq-businessid")]
    [InlineData("under")]
    [InlineData("eq-or-under")]
    [InlineData("eq-useroruserteams")]
    [InlineData("EQ")]
    public void Operators_of_users_and_hierarchies_are_refused(string name) =>
        Refused($"<fetch><entity name='t'><filter><condition attribute='a' operator='{name}' value='1'/></filter></entity></fetch>");

    [Theory]
    [InlineData("eq", 0)]
    [InlineData("eq", 2)]
    [InlineData("null", 1)]
    [InlineData("in", 0)]
    [InlineData("between", 1)]
    public void The_number_of_values_must_fit(string name, int count) =>
        Refused($"<fetch><entity name='t'><filter><condition attribute='a' operator='{name}'>{string.Concat(Enumerable.Repeat("<value>1</value>", count))}</condition></filter></entity></fetch>");

    [Theory]
    [InlineData("<link-entity name='u' from='a' to='b' link-type='exists'/>")]
    [InlineData("<link-entity name='u' from='a' to='b' link-type='any'/>")]
    [InlineData("<link-entity name='u' from='a' to='b'><attribute name='c'/></link-entity>")]
    [InlineData("<link-entity name='u' from='a' to='b' alias='pq_1'/>")]
    [InlineData("<link-entity name='u' from='a' to='b' alias='x'/><link-entity name='u' from='a' to='b' alias='x'/>")]
    [InlineData("<link-entity name='u' from='a'/>")]
    [InlineData("<link-entity name='u' from='a' to='b' intersect='maybe'/>")]
    [InlineData("<link-entity name='u' from='a' to='b' intersect='TRUE'/>")]
    [InlineData("<link-entity name='u' from='a' to='b' intersect='1'/>")]
    [InlineData("<link-entity name='u' from='a' to='b' intersect=''/>")]
    [InlineData("<link-entity name='u' from='a' to='b' visible='maybe'/>")]
    [InlineData("<link-entity name='u' from='a' to='b' visible='0'/>")]
    [InlineData("<link-entity name='u' from='a' to='b' visible='false'><attribute name='c'/></link-entity>")]
    [InlineData("<filter visible='false'><condition attribute='a' operator='null'/></filter>")]
    [InlineData("<link-entity name='u' from='a' to='b' intersect='true'><attribute name='c'/></link-entity>")]
    [InlineData("<filter><link-entity name='u' from='a' to='b' link-type='any' intersect='maybe'/></filter>")]
    [InlineData("<filter intersect='true'><condition attribute='a' operator='null'/></filter>")]
    [InlineData("<filter><link-entity name='u' from='a' to='b'/></filter>")]
    [InlineData("<filter><link-entity name='u' from='a' to='b' link-type='any'><attribute name='c'/></link-entity></filter>")]
    [InlineData("<filter><condition attribute='a' operator='null' entityname='other'/></filter>")]
    [InlineData("<order attribute='a' entityname='other'/>")]
    [InlineData("<link-entity name='u' from='a' to='b' alias='a123456789012345678901234567890b'/>")]
    public void Joins_and_aliases_are_checked(string content) => Refused($"<fetch><entity name='t'>{content}</entity></fetch>");

    /// <summary>Tools of Dataverse write them on the table of a many-to-many relationship. They say nothing about the rows.</summary>
    [Theory]
    [InlineData("intersect='true'")]
    [InlineData("intersect='false'")]
    [InlineData("visible='true'")]
    [InlineData("visible='false'")]
    [InlineData("visible='false' intersect='true'")]
    public void The_marks_of_a_link_table_change_nothing(string marks)
    {
        Assert.Equal(Written(""), Written($" {marks}"));

        static string Written(string mark)
        {
            var xml = $"<fetch><entity name='t'><filter><link-entity name='tu' from='tid' to='tid' link-type='any'{mark}/></filter>"
                + $"<link-entity name='tu' from='tid' to='tid'{mark}><link-entity name='u' from='uid' to='uid' alias='x'><attribute name='c'/></link-entity></link-entity></entity></fetch>";
            var text = new FetchXml(xml.Length, 0);
            text.AppendLiteral(xml);
            return QueryWriter.Write(FetchQuery.Parse(text).Root, "tid", RowPredicate.Everything, new QueryPage(50));
        }
    }

    [Fact]
    public void Entities_and_large_texts_are_refused()
    {
        Refused("<!DOCTYPE fetch [<!ENTITY a 'b'>]><fetch><entity name='t'/></fetch>");
        Refused($"<fetch><entity name='t'/>{new string(' ', 70_000)}</fetch>");
    }

    [Fact]
    public void Wildcards_of_a_value_are_escaped_and_those_of_the_handler_stay()
    {
        var typed = "50%_[a]";
        var query = FetchQuery.Parse($"<fetch><entity name='t'><filter><condition attribute='a' operator='like' value='%{typed}%'/><condition attribute='a' operator='eq' value='{typed}'/></filter></entity></fetch>");

        Assert.Equal(["%50[%][_][[]a]%", typed], query.Root.Filters.Single().Conditions.Select(condition => condition.Values.Single()));
        Assert.Equal("%50[%][_][[]a]%", FetchQuery.From("t").Where("a", Comparison.Contains, typed).Root.Filters.Single().Conditions.Single().Values.Single());
    }

    [Fact]
    public void The_builder_makes_a_new_query_each_time()
    {
        var all = FetchQuery.From("smp_case").Select("smp_title");
        var open = all.Where("statuscode", Comparison.Equal, Status.Open).Where("smp_note", Comparison.NotEqual, "x").OrderBy("createdon", descending: true);

        Assert.Empty(all.Root.Filters);
        Assert.Equal(2, open.Root.Filters.Length);
        // Dataverse leaves out rows with an empty column, which "not equal" does not say.
        Assert.Equal(["ne", "null"], open.Root.Filters[1].Conditions.Select(condition => condition.Operator));
        Assert.True(open.Root.Filters[1].IsOr);
    }

    [Fact]
    public void In_with_no_value_matches_nothing_and_never_everything()
    {
        var query = FetchQuery.From("t").Where("a", Comparison.In, Array.Empty<Guid>()).OrderBy("b");

        Assert.True(query.MatchesNothing);
        Assert.Equal(2, FetchQuery.From("t").Where("a", Comparison.In, new List<int> { 1, 2 }).Root.Filters.Single().Conditions.Single().Values.Length);
    }

    [Fact]
    public void The_builder_refuses_what_is_no_column_or_value()
    {
        var query = FetchQuery.From("t");
        Assert.Throws<ArgumentException>(() => query.Select("a b"));
        Assert.Throws<ArgumentException>(() => query.OrderBy("a' or"));
        Assert.Throws<ArgumentException>(() => query.Where("a", Comparison.Equal));
        Assert.Throws<ArgumentException>(() => query.Where("a", Comparison.Equal, new object()));
        Assert.Throws<ArgumentException>(() => query.Where("a", Comparison.Equal, null!, null!));
        Assert.Equal(ErrorCode.Invalid, Assert.Throws<PortaqorException>(() => query.Where("a", Comparison.Equal, "x\u0001")).Code);
    }

    private static void Refused(string xml)
    {
        var text = new FetchXml(xml.Length, 0);
        text.AppendLiteral(xml);
        Assert.Equal(ErrorCode.Invalid, Assert.Throws<PortaqorException>(() => FetchQuery.Parse(text)).Code);
    }

    private enum Status
    {
        Open = 1,
    }
}
