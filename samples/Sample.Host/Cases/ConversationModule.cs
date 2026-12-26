using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Portaqor;

namespace Sample.Cases;

/// <summary>Comments on a case like a chat, and who is typing: a live message and shared state on the scope of the case.</summary>
public sealed class ConversationModule : IPortaqorModule
{
    public void Register(PortaqorBuilder p)
    {
        p.Message<CommentAdded>("comment", "case");
        p.State<Typing>("typing", "case", expiresAfter: TimeSpan.FromSeconds(45));

        p.Operation<CaseKey, CommentList>("case.comments").OnList("smp_comment").Allow(Rule.Baseline()).Reads("smp_text", "smp_contactid", "smp_caseid", "createdon")
            .ReadsFrom("contact", "fullname").ReadOnly()
            .Handle(async (context, input, cancellationToken) =>
            {
                var query = FetchQuery.From("smp_comment").Select("smp_text", "smp_contactid").Where("smp_caseid", Comparison.Equal, input.CaseId).OrderBy("createdon", descending: true);
                var page = await context.List.QueryAsync<CommentRow>(query, new PageRequest(Size: 100), cancellationToken);
                // One page, the newest, so that a long conversation still shows what was just said. The oldest of them comes first.
                return new CommentList([.. page.Items.Reverse().Select(row => new Comment(row.Text, row.Author, row.ContactId == context.Originator.ContactId))]);
            });

        p.Operation<NewComment, None>("case.comment").OnCreate("smp_comment").Under("smp_caseid", "smp_case", input => input.CaseId).Allow(Rule.Baseline())
            .Writes("smp_name", "smp_text").Lookup("smp_contactid", "contact")
            .Handle(async (context, input, cancellationToken) =>
            {
                await context.NewRecords.CreateAsync(new { smp_name = context.Reference, smp_text = input.Text, smp_contactid = context.Originator.ContactId }, cancellationToken);
                // The message says only that something is new. Each page reads the comments again, with its own rights.
                await context.Live.SendAsync("case", input.CaseId, new CommentAdded(context.Originator.ContactId), cancellationToken);
                return None.Value;
            });

        p.Operation<Presence, TypingList>("case.typing").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline())
            .Handle(async (context, input, cancellationToken) =>
            {
                var me = $"{context.Originator.ContactId:N}";
                if (input.IsTyping is true) await context.State.SetAsync("typing", input.CaseId, me, new Typing(context.Originator.ContactId), cancellationToken);
                if (input.IsTyping is false) await context.State.RemoveAsync("typing", input.CaseId, me, cancellationToken);
                return new TypingList([.. (await context.State.GetAsync<Typing>("typing", input.CaseId, cancellationToken)).Values]);
            });
    }
}

public sealed record NewComment(Guid CaseId, [StringLength(2000, MinimumLength = 1)] string Text);

public sealed record CommentRow(
    [property: JsonPropertyName("smp_text")] string? Text, [property: JsonPropertyName("smp_contactid")] Guid? ContactId,
    [property: JsonPropertyName("smp_contactid@label")] string? Author);

public sealed record Comment([property: JsonPropertyName("smp_text")] string? Text, string? Author, bool Mine);

public sealed record CommentList(IReadOnlyList<Comment> Items);

public sealed record CommentAdded(Guid? By);

/// <param name="CaseId">The case.</param>
/// <param name="IsTyping">Null only asks.</param>
public sealed record Presence(Guid CaseId, bool? IsTyping = null);

public sealed record Typing(Guid? Contact);

public sealed record TypingList(IReadOnlyList<Typing> Items);
