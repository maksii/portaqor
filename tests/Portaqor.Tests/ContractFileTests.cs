using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Tests.ContractTypes;

namespace Portaqor.Tests
{
    /// <summary>What <c>contract</c> writes. That TypeScript accepts it is a test of its own, because it needs the compiler.</summary>
    public sealed class ContractFileTests
    {
        private const string Header = "// Written by the command \"contract\" of the host. Do not change it by hand: run the command again.\n\n";

        [Fact]
        public void A_site_contract_omits_private_names_and_types_and_keeps_shared_job_results()
        {
            var model = TestModel.Create(p =>
            {
                p.Operation<Approval, None>("secret").OnList("account").OnSites("customers").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
                p.Job<Approval, None>("shared").WithoutRecord("test").OnSites("customers").SharedWith("partners").Allow(Rule.SignedIn()).StartableByPages().Handle((_, _, _) => throw new NotSupportedException());
                p.Scope("hidden").WithoutRecord("test").OnSites("customers").Allow(Rule.SignedIn()).Conversations<Approval>(20, TimeSpan.FromMinutes(5));
                p.Message<Approval>("hidden.update", "hidden");
                p.State<Approval>("hidden.state", "hidden", TimeSpan.FromMinutes(10));
            }, TestModel.Named()).Require();

            var text = ContractCommand.Write(model.Registrations, model.Sites.Find("partners")!);
            Assert.Contains("'shared': { input: never", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Approval", text, StringComparison.Ordinal);
            Assert.DoesNotContain("secret", text, StringComparison.Ordinal);
            Assert.DoesNotContain("hidden", text, StringComparison.Ordinal);
        }

        [Fact]
        public void State_changes_name_the_state_and_never_describe_private_values()
        {
            var text = Write(p =>
            {
                p.Scope("orders").WithoutRecord("test").Allow(Rule.SignedIn());
                p.State<ActivityState>("activity", "orders", TimeSpan.FromMinutes(5));
                p.State<ActivityState>("quiet", "orders", new StateOptions { AnnounceChanges = false });
                p.ServerState<ActivityState>("secret", TimeSpan.FromMinutes(5));
            });
            Assert.Contains("'activity': never;", text, StringComparison.Ordinal);
            foreach (var privateName in new[] { "ActivityState", "contactId", "secret", "quiet" })
                Assert.DoesNotContain(privateName, text, StringComparison.Ordinal);
        }

        public sealed record ActivityState(Guid ContactId);

        [Fact]
        public void Every_registration_that_pages_use_is_in_the_file()
        {
            var text = Write(p =>
            {
                p.Operation<OrderRead, Order>("order.read").OnRecord("smp_order", input => input.OrderId, Privilege.Read).Allow(Rule.Baseline()).Handle((_, _, _) => throw new NotSupportedException());
                p.Operation<OrderRead, OutgoingFile>("order.print").OnRecord("smp_order", input => input.OrderId, Privilege.Read).Allow(Rule.Baseline()).Handle((_, _, _) => throw new NotSupportedException());
                p.Operation<None, Page<Order>>("order.list").OnList("smp_order").Allow(Rule.Baseline()).Handle((_, _, _) => throw new NotSupportedException());
                p.Job<OrderRead, None>("order.export").OnRecord("smp_order", input => input.OrderId, Privilege.Read).Allow(Rule.Baseline()).StartableByPages()
                    .Input<Approval>("approval", Rule.Baseline()).Handle((_, _, _) => throw new NotSupportedException());
                p.Job<OrderRead, None>("order.clean").OnRecord("smp_order", input => input.OrderId, Privilege.Read).Allow(Rule.Baseline()).Handle((_, _, _) => throw new NotSupportedException());
                p.Files("order.files", "smp_order").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.List | FileActions.Download | FileActions.Delete);
                p.Scope("order").OnRecord("smp_order").Allow(Rule.Baseline()).Conversations<Approval>(20, TimeSpan.FromMinutes(5));
                p.Scope("area").WithoutRecord("For a test.").Allow(Rule.SignedIn());
                p.Message<Approval>("order.approved", "order");
                p.State<Order>("editing", "order", new StateOptions { ExpiresAfter = TimeSpan.FromMinutes(1), ExportValueType = true });
                p.ServerState<Order>("internal", TimeSpan.FromMinutes(5));
            });

            Assert.Equal(
                Header + """
                export interface Contract {
                  operations: {
                    'order.files.delete': { input: FileInput; result: { [name: string]: never } };
                    'order.files.download': { input: FileInput; result: Blob };
                    'order.files.list': { input: FileListInput; result: FilePage };
                    'order.list': { input: { [name: string]: never }; result: PageOfOrder };
                    'order.print': { input: OrderRead; result: Blob };
                    'order.read': { input: OrderRead; result: Order };
                  };
                  jobs: {
                    'order.clean': { input: never; result: { [name: string]: never }; progress: unknown; inputs: {} };
                    'order.export': { input: OrderRead; result: { [name: string]: never }; progress: unknown; inputs: { 'approval': Approval } };
                  };
                  scopes: 'area' | 'order';
                  conversations: {
                    'order': { input: Approval; data: Approval };
                  };
                  messages: {
                    'order.approved': Approval;
                  };
                  states: {
                    'editing': Order;
                  };
                }

                export interface Approval {
                  approved: boolean;
                }

                export interface FileInfo {
                  id: string;
                  name: string;
                  contentType: string;
                  size: number;
                  createdOn: string;
                  mine: boolean;
                }

                export interface FileInput {
                  recordId: string;
                  fileId: string;
                }

                export interface FileListInput {
                  recordId: string;
                  page?: string | null;
                }

                export interface FilePage {
                  items: FileInfo[];
                  nextToken?: string;
                }

                export interface Order {
                  title: string;
                  note: string | null;
                }

                export interface OrderRead {
                  orderId: string;
                }

                export interface PageOfOrder {
                  items: Order[];
                  nextToken: string | null;
                }

                """, text);
        }

        [Fact]
        public void Without_registrations_every_section_is_empty()
        {
            Assert.Equal(
                Header + """
                export interface Contract {
                  operations: {};
                  jobs: {};
                  scopes: never;
                  conversations: {};
                  messages: {};
                  states: {};
                }

                """, Write(_ => { }));
        }

        [Fact]
        public void A_page_cannot_start_a_private_job_and_never_sees_its_input_declaration()
        {
            var text = Write(p => p.Job<OrderRead, None>("order.clean").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException()));

            Assert.Contains("'order.clean': { input: never;", text, StringComparison.Ordinal);
            Assert.DoesNotContain("OrderRead", text, StringComparison.Ordinal);
        }

        [Fact]
        public void What_is_switched_off_is_not_in_the_file()
        {
            static void Register(PortaqorBuilder p)
            {
                p.Operation<None, None>("on").WithoutRecord("For a test.").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
                p.Operation<OrderRead, None>("off").WithoutRecord("For a test.").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
            }

            Assert.Contains("'off'", Write(Register), StringComparison.Ordinal);
            var text = Write(Register, ("Portaqor:Disabled", "off"));
            Assert.Contains("'on'", text, StringComparison.Ordinal);
            Assert.DoesNotContain("'off'", text, StringComparison.Ordinal);
            Assert.DoesNotContain("OrderRead", text, StringComparison.Ordinal);
        }

        [Fact]
        public void The_order_of_the_registrations_does_not_matter()
        {
            Action<PortaqorBuilder>[] parts =
            [
                p => p.Operation<ContractTypes.Other.Order, Order>("a").WithoutRecord("For a test.").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException()),
                p => p.Operation<OrderRead, ContractTypes.Other.Order>("b").WithoutRecord("For a test.").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException()),
                p => p.Scope("c").WithoutRecord("For a test.").Allow(Rule.SignedIn()),
                p => p.Scope("d").WithoutRecord("For a test.").Allow(Rule.SignedIn()),
            ];

            Assert.Equal(Write(p => Array.ForEach(parts, part => part(p))), Write(p => Array.ForEach([.. parts.Reverse()], part => part(p))));
        }

        /// <summary>Each line is one property, as a page sends it and as it receives it.</summary>
        [Fact]
        public void A_type_says_what_the_service_reads_and_writes()
        {
            var types = new TypeScriptTypes();
            types.Add(typeof(Everything), isInput: true);
            types.Add(typeof(Everything), isInput: false);
            var text = types.Declarations();

            Assert.Equal(("EverythingInput", "Everything"), (types.Text(typeof(Everything), true), types.Text(typeof(Everything), false)));
            Assert.Equal(
                """
                text: string;
                maybe: string | null;
                withDefault?: number;
                number?: number | null;
                day?: string;
                moment?: string | null;
                bytes?: string;
                names?: string[];
                gaps?: (string | null)[];
                counts?: { [key: string]: (number | null)[] };
                size?: Size;
                rights?: Rights;
                'odd-name'?: string;
                line?: Line | null;
                lines?: Line[];
                needed?: string;
                wide?: number | string;
                free?: unknown;
                writeOnly?: string;
                """, Lines(text, "EverythingInput"));
            Assert.Equal(
                """
                text: string;
                maybe: string | null;
                withDefault: number;
                number: number | null;
                day: string;
                moment: string | null;
                bytes: string;
                names: string[];
                gaps: (string | null)[];
                counts: { [key: string]: (number | null)[] };
                size: Size;
                rights: Rights;
                'odd-name': string;
                line: Line | null;
                lines: Line[];
                needed: string | null;
                rarely?: number;
                wide: string;
                free: unknown;
                calculated: number;
                """, Lines(text, "Everything"));
            Assert.Contains("export type Size = 'Small' | 'Very large';", text, StringComparison.Ordinal);
            // Several flags are one text.
            Assert.Contains("export type Rights = string;", text, StringComparison.Ordinal);
            // The same in both directions.
            Assert.DoesNotContain("LineInput", text, StringComparison.Ordinal);
            Assert.Equal("product: string;\nparent: Line | null;", Lines(text, "Line"));
        }

        /// <summary>The declaration is no invention: the serializer of the calls accepts and writes exactly that.</summary>
        [Fact]
        public void The_service_reads_and_writes_what_the_types_say()
        {
            var contract = new InputContract(typeof(Everything));
            object Read(string json) => contract.Read(System.Text.Encoding.UTF8.GetBytes(json), null!);

            Assert.Null(((Everything)Read("""{"text":"a","maybe":null,"needed":"b"}""")).Maybe);
            Assert.Throws<PortaqorException>(() => Read("""{"text":"a","needed":"b"}"""));
            Assert.Throws<PortaqorException>(() => Read("""{"text":null,"maybe":null,"needed":"b"}"""));
            Assert.Throws<PortaqorException>(() => Read("""{"text":"a","maybe":null,"needed":null}"""));
            Assert.Throws<PortaqorException>(() => Read("""{"text":"a","maybe":null,"needed":"b","names":[null]}"""));
            var full = (Everything)Read("""{"text":"a","maybe":null,"needed":"b","gaps":[null],"counts":{"x":[1,null]},"size":"Very large","odd-name":"c","wide":"7","writeOnly":"d"}""");
            Assert.Equal((Size.VeryLarge, 7L), (full.Size, full.Wide));

            var written = JsonSerializer.SerializeToElement(full, PortaqorJson.Plain);
            Assert.Equal(
                ["text", "maybe", "withDefault", "number", "day", "moment", "bytes", "names", "gaps", "counts", "size", "rights", "odd-name", "line", "lines", "needed", "wide", "free", "calculated"],
                written.EnumerateObject().Select(property => property.Name));
            Assert.Equal(("Very large", "7"), (written.GetProperty("size").GetString(), written.GetProperty("wide").GetString()));
        }

        [Fact]
        public void Derived_types_are_told_apart_by_their_property()
        {
            var types = new TypeScriptTypes();
            types.Add(typeof(Contact), isInput: false);
            types.Add(typeof(Step), isInput: true);

            Assert.Equal(
                """
                export type Contact = ({ $type: 'mail' } & Mail) | ({ $type: 'call' } & Call);

                export interface Call {
                  number: string;
                  label: string;
                }
                """.Split("\n\n").Order(), types.Declarations().Split("\n\n").Where(part => part.Contains(" Contact ", StringComparison.Ordinal) || part.Contains(" Call ", StringComparison.Ordinal)).Order());
            Assert.Contains("export type Step = ({ kind: 1 } & Wait) | { note?: string; };", types.Declarations(), StringComparison.Ordinal);
            Assert.Equal("""{"$type":"mail","address":"a","label":"b"}""", JsonSerializer.Serialize<Contact>(new Mail("a") { Label = "b" }, PortaqorJson.Plain));
        }

        [Fact]
        public void A_generic_type_says_where_its_own_type_can_be_null()
        {
            var types = new TypeScriptTypes();
            types.Add(typeof(Envelope<Item>), isInput: false);
            types.Add(typeof(Envelope<int>), isInput: false);

            Assert.Equal(
                """
                value: Item;
                maybe: Item | null;
                all: Item[];
                gaps: (Item | null)[];
                byName: { [key: string]: Item[] };
                byGap: { [key: string]: (Item | null)[] };
                note: string | null;
                """, Lines(types.Declarations(), "EnvelopeOfItem"));
            Assert.StartsWith("value: number;\nmaybe: number;\nall: number[];", Lines(types.Declarations(), "EnvelopeOfInt32"), StringComparison.Ordinal);
        }

        [Fact]
        public void Types_with_the_same_name_get_more_of_their_full_name()
        {
            var types = new TypeScriptTypes();
            types.Add(typeof(Order), isInput: false);
            types.Add(typeof(ContractTypes.Other.Order), isInput: false);
            types.Add(typeof(Outer.Contract), isInput: false);
            types.Add(typeof(Page<Outer.Contract>), isInput: false);
            types.Declarations();

            Assert.Equal(
                ["ContractTypesOrder", "OtherOrder", "OuterContract", "PageOfContract"],
                new[] { typeof(Order), typeof(ContractTypes.Other.Order), typeof(Outer.Contract), typeof(Page<Outer.Contract>) }.Select(type => types.Text(type, false)));
        }

        [Fact]
        public void A_type_that_holds_a_different_one_is_different_too()
        {
            var types = new TypeScriptTypes();
            types.Add(typeof(Basket), isInput: true);
            types.Add(typeof(Basket), isInput: false);

            Assert.Equal(
                """
                export interface Basket {
                  items: Item[];
                }

                export interface BasketInput {
                  items: ItemInput[];
                }

                export interface Item {
                  count: number;
                }

                export interface ItemInput {
                  count?: number;
                }


                """, types.Declarations());
        }

        [Theory]
        [InlineData("plain", "plain")]
        [InlineData("two words", "'two words'")]
        [InlineData("it's", @"'it\u0027s'")]
        [InlineData("a\"b\\c\n", @"'a\u0022b\\c\n'")]
        [InlineData("1a", "'1a'")]
        [InlineData("", "''")]
        public void A_name_is_quoted_when_it_must_be(string name, string expected) => Assert.Equal(expected, TypeScriptTypes.Key(name));

        private static string Write(Action<PortaqorBuilder> register, params (string, string?)[] settings) =>
            ContractCommand.Write(TestModel.Valid(register, null, settings));

        private static string Lines(string text, string name)
        {
            var start = text.IndexOf($"export interface {name} {{\n", StringComparison.Ordinal);
            var body = text[(text.IndexOf('\n', start) + 1)..text.IndexOf("\n}\n", start, StringComparison.Ordinal)];
            return string.Join('\n', body.Split('\n').Select(line => line[2..]));
        }
    }
}

namespace Portaqor.Tests.ContractTypes
{
    internal sealed record OrderRead(Guid OrderId);

    internal sealed record Order(string Title, string? Note);

    internal sealed record Approval(bool Approved);

    internal sealed record Basket(IReadOnlyList<Item> Items);

    internal sealed record Item(int Count = 1);

    internal sealed record Envelope<T>(
        T Value, T? Maybe, IReadOnlyList<T> All, T?[] Gaps, Dictionary<string, List<T>> ByName, Dictionary<string, List<T?>> ByGap, string? Note);

    internal enum Size
    {
        Small,
        [JsonStringEnumMemberName("Very large")]
        VeryLarge,
    }

    [Flags]
    internal enum Rights
    {
        None = 0,
        Read = 1,
        Write = 2,
    }

    internal sealed record Line(string Product, Line? Parent);

    internal sealed record Everything(string Text, string? Maybe, int WithDefault = 3)
    {
        public int? Number { get; init; }

        public DateOnly Day { get; init; }

        public DateTimeOffset? Moment { get; init; }

        public byte[] Bytes { get; init; } = [];

        public IReadOnlyList<string> Names { get; init; } = [];

        public string?[] Gaps { get; init; } = [];

        public Dictionary<string, int?[]> Counts { get; init; } = [];

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public Size Size { get; init; }

        public Rights Rights { get; init; }

        [JsonPropertyName("odd-name")]
        public string OddName { get; init; } = "";

        public Line? Line { get; init; }

        public List<Line> Lines { get; init; } = [];

        [Required]
        public string? Needed { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Rarely { get; private init; }

        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
        public long Wide { get; init; }

        [JsonConverter(typeof(OwnForm))]
        public DateOnly Free { get; init; }

        public string WriteOnly { init => Rarely = value.Length > 100 ? 1 : null; }

        public int Calculated => Day.Day;

        [JsonIgnore]
        public string Hidden { get; init; } = "";
    }

    internal sealed class OwnForm : JsonConverter<DateOnly>
    {
        public override DateOnly Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => default;

        public override void Write(Utf8JsonWriter writer, DateOnly value, JsonSerializerOptions options) => writer.WriteNumberValue(value.DayNumber);
    }

    [JsonDerivedType(typeof(Mail), "mail")]
    [JsonDerivedType(typeof(Call), "call")]
    internal abstract record Contact
    {
        public string Label { get; init; } = "";
    }

    internal sealed record Mail(string Address) : Contact;

    internal sealed record Call(string Number) : Contact;

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(Wait), 1)]
    internal record Step
    {
        public string Note { get; init; } = "";
    }

    internal sealed record Wait(int Seconds) : Step;

    internal static class Outer
    {
        internal sealed record Contract(string Name);
    }
}

namespace Portaqor.Tests.ContractTypes.Other
{
    internal sealed record Order(int Number);
}
