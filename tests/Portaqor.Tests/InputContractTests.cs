using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Portaqor.Definitions;

namespace Portaqor.Tests;

public sealed class InputContractTests
{
    private static readonly InputContract Order = new(typeof(OrderInput));

    public enum Kind
    {
        Standard,
        Express,
    }

    [Fact]
    public void Valid_input_is_bound()
    {
        var order = Assert.IsType<OrderInput>(Read("""{"id":"10000000-0000-0000-0000-000000000001","title":"Chairs","kind":"Express","lines":[{"product":"A","count":2}],"note":null}"""));

        Assert.Equal((Kind.Express, "A", 2), (order.Kind, order.Lines[0].Product, order.Lines[0].Count));
    }

    [Fact]
    public void An_input_without_content_is_an_empty_object()
    {
        var nothing = new InputContract(typeof(None));

        Assert.Equal(None.Value, nothing.Read("{}"u8.ToArray(), null!));
        Assert.Throws<PortaqorException>(() => nothing.Read("""{"id":1}"""u8.ToArray(), null!));
        Assert.Equal(None.Value, nothing.ReadLenient(nothing.Write(None.Value), null!));
    }

    [Theory]
    [InlineData("null", "$")]
    [InlineData("", "$")]
    [InlineData("[]", "$")]
    [InlineData("{} {}", "$")]
    [InlineData("""{"id":"10000000-0000-0000-0000-000000000001","title":"x","lines":[],"extra":1}""", "extra")]
    [InlineData("""{"id":"10000000-0000-0000-0000-000000000001","title":"x","lines":[],"Title":"y"}""", "Title")]
    [InlineData("""{"id":"10000000-0000-0000-0000-000000000001","title":"x","t\u0069tle":"y","lines":[]}""", "title")]
    [InlineData("""{"id":"10000000-0000-0000-0000-000000000001","title":null,"lines":[]}""", "title")]
    [InlineData("""{"id":"{10000000-0000-0000-0000-000000000001}","title":"x","lines":[]}""", "id")]
    [InlineData("""{"id":"10000000-0000-0000-0000-000000000001","title":"x","kind":1,"lines":[]}""", "kind")]
    [InlineData("""{"id":"10000000-0000-0000-0000-000000000001","title":"x","lines":[{"product":"A","count":"2"}]}""", "lines[0].count")]
    public void Json_that_does_not_fit_is_refused_with_its_field(string json, string field) => Assert.Equal([field], Refused(json).Keys);

    [Fact]
    public void Missing_fields_are_named_at_every_level()
    {
        Assert.Equal(["id", "lines", "title"], Refused("{}").Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["lines[1].count"], Refused("""{"id":"10000000-0000-0000-0000-000000000001","title":"x","lines":[{"product":"A","count":1},{"product":"B"}]}""").Keys);
    }

    [Theory]
    [InlineData("""a\u0000b""", false)]
    [InlineData("""a\\u0000b""", true)]
    [InlineData("""a\\\u0000b""", false)]
    [InlineData("""a\u0001b""", true)]
    [InlineData("""\\\\u0000""", true)]
    public void The_null_character_is_refused_only_when_it_is_one(string title, bool isValid)
    {
        var json = $$"""{"id":"10000000-0000-0000-0000-000000000001","title":"{{title}}","lines":[]}""";
        if (isValid) Read(json);
        else Refused(json);
    }

    [Theory]
    [InlineData("""[{"product":"A"}]""", "[0].count")]
    [InlineData("""[{"product":"A","count":"two"}]""", "[0].count")]
    public void A_field_in_a_top_level_array_keeps_its_index(string json, string expected)
    {
        var contract = new InputContract(typeof(Line[]));
        var error = Assert.Throws<PortaqorException>(() => contract.Read(Encoding.UTF8.GetBytes(json), NoServices.Instance));
        Assert.Equal([expected], error.Fields!.Keys);
    }

    [Fact]
    public void A_custom_validator_cannot_overfill_the_field_and_message_limits()
    {
        var contract = new InputContract(typeof(ManyErrors));
        var error = Assert.Throws<PortaqorException>(() => contract.Validate(new ManyErrors(), NoServices.Instance));
        Assert.Equal(20, error.Fields!.Count);
        Assert.Equal(10, error.Fields["first"].Length);
    }

    private sealed class ManyErrors : IValidatableObject
    {
        public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
        {
            for (var i = 0; i < 50; i++) yield return new ValidationResult("Invalid", ["first"]);
            yield return new ValidationResult("Invalid", Enumerable.Range(1, 50).Select(i => $"field{i}"));
        }
    }

    [Fact]
    public void The_null_character_in_a_result_is_replaced()
    {
        var json = new OutputContract(typeof(string[])).Write(new[] { "a\0b\0", @"\u0000", @"\" + "\0" });

        Assert.Equal(["a\uFFFDb\uFFFD", @"\u0000", @"\" + "\uFFFD"], JsonSerializer.Deserialize<string[]>(json)!);
    }

    [Fact]
    public void An_empty_id_is_refused_everywhere()
    {
        Assert.Equal(["id"], Refused("""{"id":"00000000-0000-0000-0000-000000000000","title":"x","lines":[]}""").Keys);
        Assert.Equal(["related[1]"], Refused(
            """{"id":"10000000-0000-0000-0000-000000000001","title":"x","lines":[],"related":["10000000-0000-0000-0000-000000000001","00000000-0000-0000-0000-000000000000"]}""").Keys);
    }

    [Theory]
    [InlineData(typeof(HasObject))]
    [InlineData(typeof(HasNode))]
    [InlineData(typeof(HasElement))]
    [InlineData(typeof(HasNested))]
    [InlineData(typeof(HasExtension))]
    [InlineData(typeof(object))]
    [InlineData(typeof(Dictionary<string, object>))]
    public void Types_without_declared_fields_are_refused(Type type) => Assert.Throws<NotSupportedException>(() => new InputContract(type));

    [Fact]
    public void A_type_that_contains_itself_is_possible()
    {
        var contract = new InputContract(typeof(Tree));

        var fields = Assert.Throws<PortaqorException>(() => contract.Read("""{"name":"a","children":[{"name":"","children":[]}]}"""u8.ToArray(), NoServices.Instance)).Fields!;

        Assert.Equal(["children[0].name"], fields.Keys);
    }

    /// <summary>The serializer refuses null for a field, and lets it through as an entry of a list.</summary>
    [Fact]
    public void Null_in_a_list_is_refused_where_the_type_does_not_allow_it()
    {
        var contract = new InputContract(typeof(Lists));

        var fields = Assert.Throws<PortaqorException>(() => contract.Read(
            """{"names":["a",null],"notes":[null],"groups":[["a"],["b",null],null],"labels":{"a":null},"counts":[null]}"""u8.ToArray(), NoServices.Instance)).Fields!;
        Assert.Equal(["groups[1][1]", "groups[2]", "labels.a", "names[1]"], fields.Keys.Order(StringComparer.Ordinal));

        Assert.Equal(["[1]"], Assert.Throws<PortaqorException>(() => new InputContract(typeof(string[])).Read("""["a",null]"""u8.ToArray(), NoServices.Instance)).Fields!.Keys);
        Assert.Equal([1, null], Assert.IsType<int?[]>(new InputContract(typeof(int?[])).Read("[1,null]"u8.ToArray(), NoServices.Instance)));
    }

    [Fact]
    public void An_optional_value_is_read_and_checked()
    {
        var contract = new InputContract(typeof(Optional));

        var input = Assert.IsType<Optional>(contract.Read("""{"count":3,"isOpen":true,"from":"2026-12-23","price":1.5,"line":{"product":"A","count":1}}"""u8.ToArray(), NoServices.Instance));
        Assert.Equal(new Optional(3, true, new DateOnly(2026, 12, 23), 1.5m, new Point("A", 1)), input);

        var fields = Assert.Throws<PortaqorException>(() => contract.Read("""{"count":11,"line":{"product":"A","count":0}}"""u8.ToArray(), NoServices.Instance)).Fields!;
        Assert.Equal(["count", "line.count"], fields.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Attributes_on_parameters_properties_and_the_object_are_checked()
    {
        var fields = Refused("""{"id":"10000000-0000-0000-0000-000000000001","title":"much too long a title","note":"!","lines":[{"product":"A","count":0}],"addresses":{"home":{"city":""}}}""");

        Assert.Equal(["addresses.home.city", "lines[0].count", "note", "title"], fields.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["The title has at most 10 characters."], fields["title"]);
        // The rule about the whole object runs when its fields are valid.
        Assert.Equal(["lines"], Refused("""{"id":"10000000-0000-0000-0000-000000000001","title":"forbidden","lines":[]}""").Keys);
    }

    [Fact]
    public void Unknown_fields_of_another_system_are_ignored_and_nothing_else()
    {
        const string Json = """{"id":"10000000-0000-0000-0000-000000000001","title":"x","lines":[],"extra":{"a":1}}""";
        Assert.IsType<OrderInput>(Order.ReadLenient(Encoding.UTF8.GetBytes(Json), NoServices.Instance));

        Assert.Throws<PortaqorException>(() => Order.ReadLenient("""{"title":"x","lines":[]}"""u8.ToArray(), NoServices.Instance));
    }

    [Fact]
    public void The_hash_depends_on_content_and_not_on_writing()
    {
        var first = Read("""{"id":"10000000-0000-0000-0000-000000000001","title":"x","lines":[],"note":"n1"}""");
        var second = Read("""{ "note":"n\u0031", "lines":[ ], "title":"x", "id":"10000000-0000-0000-0000-000000000001" }""");
        var third = Read("""{"id":"10000000-0000-0000-0000-000000000001","title":"x","lines":[],"note":"n2"}""");

        Assert.Equal(Order.Hash(first), Order.Hash(second));
        Assert.NotEqual(Order.Hash(first), Order.Hash(third));
        Assert.Equal(Order.HashForPage(first, "n1"), Order.HashForPage(third, "n2"));
        // The first page has no token at all.
        Assert.Equal(Order.HashForPage(Read("""{"id":"10000000-0000-0000-0000-000000000001","title":"x","lines":[]}"""), null), Order.HashForPage(first, "n1"));
        // Only a field at the top can be the page token.
        var (one, two) = (Read("""{"id":"10000000-0000-0000-0000-000000000001","title":"x","lines":[{"product":"n1","count":1}]}"""),
            Read("""{"id":"10000000-0000-0000-0000-000000000001","title":"x","lines":[{"product":"n2","count":1}]}"""));
        Assert.NotEqual(Order.HashForPage(one, "n1"), Order.HashForPage(two, "n2"));
    }

    [Fact]
    public void Stored_input_can_be_read_again()
    {
        var order = new OrderInput(Guid.CreateVersion7(), "x", [new Line("A", 1)]) { Kind = Kind.Express };

        var again = Assert.IsType<OrderInput>(Order.ReadLenient(Order.Write(order), NoServices.Instance));

        Assert.Equal((order.Id, Kind.Express, "A"), (again.Id, again.Kind, again.Lines[0].Product));
    }

    private sealed record Named(string Text, Dictionary<string, int>? Counts = null);

    /// <summary>Half of a surrogate pair in a name or a value is wrong input, not a fault of the service.</summary>
    [Theory]
    [InlineData("""{"\ud800":1}""")]
    [InlineData("""{"text":"a","\udc00":1}""")]
    [InlineData("""{"text":"\ud800"}""")]
    [InlineData("""{"text":"a","counts":{"\ud800":1}}""")]
    [InlineData("""{"counts":{"\udc00":1}}""")]
    public void Half_a_character_is_refused(string json)
    {
        var contract = new InputContract(typeof(Named));

        var strict = Assert.Throws<PortaqorException>(() => contract.Read(Encoding.UTF8.GetBytes(json), NoServices.Instance));
        var lenient = Record.Exception(() => contract.ReadLenient(Encoding.UTF8.GetBytes(json), NoServices.Instance));

        Assert.Equal(ErrorCode.Invalid, strict.Code);
        // Unknown fields of an event are ignored, whatever their names are.
        Assert.True(lenient is null or PortaqorException { Code: ErrorCode.Invalid }, lenient?.ToString());
    }

    private static object Read(string json) => Order.Read(Encoding.UTF8.GetBytes(json), NoServices.Instance);

    private static IReadOnlyDictionary<string, string[]> Refused(string json)
    {
        var exception = Assert.Throws<PortaqorException>(() => Read(json));
        Assert.Equal(ErrorCode.Invalid, exception.Code);
        return exception.Fields!;
    }

    private sealed record Optional([Range(1, 10)] int? Count = null, bool? IsOpen = null, DateOnly? From = null, decimal? Price = null, Point? Line = null);

    private readonly record struct Point(string Product, [Range(1, 10)] int Count);

    private sealed record Lists(
        IReadOnlyList<string> Names, IReadOnlyList<string?> Notes, List<List<string>> Groups, Dictionary<string, string> Labels, int?[] Counts);

    private sealed class NoServices : IServiceProvider
    {
        public static NoServices Instance { get; } = new();

        public object? GetService(Type serviceType) => null;
    }

    public sealed record OrderInput(
        Guid Id, [property: MaxLength(10, ErrorMessage = "The title has at most 10 characters.")] string Title, IReadOnlyList<Line> Lines) : IValidatableObject
    {
        public Kind Kind { get; init; }

        [RegularExpression("[a-z0-9]*")]
        public string? Note { get; init; }

        public IReadOnlyList<Guid>? Related { get; init; }

        public IReadOnlyDictionary<string, Address>? Addresses { get; init; }

        public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
        {
            if (Title == "forbidden") yield return new ValidationResult("At least one line.", [nameof(Lines)]);
        }
    }

    public sealed record Line(string Product, [Range(1, 100)] int Count);

    public sealed record Address([Required] string City);

    public sealed record Tree([Required] string Name, IReadOnlyList<Tree> Children);

    public sealed record HasObject(object Value);

    public sealed record HasNode(JsonObject Value);

    public sealed record HasElement(JsonElement Value);

    public sealed record HasNested(IReadOnlyList<HasObject> Values);

    public sealed class HasExtension
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Rest { get; init; }
    }
}
