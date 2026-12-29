using Portaqor;

// A small product with live updates, for tests that run several instances as processes of their own and stop, kill or freeze them.
var builder = WebApplication.CreateBuilder(args);
var settings = builder.Configuration.GetSection("LiveHost");
builder.AddPortaqor(p =>
{
    p.DataverseToken((request, _) => Task.FromResult(new DataverseToken(settings[request.Purpose is DataversePurpose.Pages ? "PagesToken" : "JobsToken"]!, DateTimeOffset.UtcNow.AddHours(1))));
    p.Scope("room").WithoutRecord("Invented for tests.").Allow(Rule.SignedIn());
    p.Scope("form").WithoutRecord("Invented for tests.").Allow(Rule.SignedIn()).TrackPresence(includeContactIds: true).Details<Typing>();
    p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn()).Conversations<Note>(50, TimeSpan.FromHours(1));
    p.State<Note>("editing", "form").EndsWithPresence();
    p.Message<Numbered>("numbered", "room");
    p.State<Note>("presence", "room", TimeSpan.FromMinutes(5));
    p.State<Note>("brief", "room", TimeSpan.FromSeconds(3));
    p.State<Note>("lock", "room", TimeSpan.FromSeconds(60));

    p.Operation<Say, None>("say").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
    {
        await context.Live.SendAsync("room", input.Room, new Numbered(input.Number), cancel);
        return None.Value;
    });
    p.Operation<NewEntry, None>("state.set").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
    {
        await context.State.SetAsync(input.Name, input.Room, input.Entry, new Note(input.Status), cancel);
        return None.Value;
    });
    p.Operation<StateName, Entries>("state.get").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle(async (context, input, cancel) =>
        new Entries([.. (await context.State.GetAsync<Note>(input.Name, input.Room, cancel)).Select(entry => new Entry(entry.Key, entry.Value.Status)).OrderBy(entry => entry.Name)]));
    p.Operation<StateName, Visitors>("who").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle(async (context, input, cancel) =>
        new Visitors([.. (await context.Live.Presence.ViewersAsync<Typing>("form", input.Room, new(), cancel)).Items.Select(viewer => new Visitor(viewer.ContactId, viewer.Details?.Part))]));
    p.Operation<Claim, Held>("claim").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
        new Held(await context.State.TrySetAsync(input.Name, input.Room, "owner", new Note(input.By), cancel)));

    // For the freshness of decisions: one instance deactivates a contact that another instance knows as active.
    p.Operation<None, None>("ping").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle((_, _, _) => Task.FromResult(None.Value));
    p.Operation<ContactChange, None>("contact.set").OnRecord("contact", input => input.ContactId, Privilege.Write).Writes("statecode", "statuscode").ChangesAccess("statecode")
        .Allow(Rule.SignedIn()).Handle(async (context, input, cancel) =>
        {
            await context.Record.UpdateAsync(new { statecode = input.IsActive ? 0 : 1, statuscode = input.IsActive ? 1 : 2 }, cancel);
            return None.Value;
        });
});

var app = builder.Build();
app.MapPortaqor();
return await app.RunPortaqorAsync(args);

internal sealed record Numbered(int Number);

internal sealed record Note(string Status);

internal sealed record Say(string Room, int Number);

internal sealed record NewEntry(string Room, string Name, string Entry, string Status);

internal sealed record StateName(string Room, string Name);

internal sealed record Entries(IReadOnlyList<Entry> Items);

internal sealed record Entry(string Name, string Status);

internal sealed record Typing(string Part);

internal sealed record Visitors(IReadOnlyList<Visitor> Items);

internal sealed record Visitor(Guid ContactId, string? Part);

internal sealed record Claim(string Room, string Name, string By);

internal sealed record Held(bool IsHeld);

internal sealed record ContactChange(Guid ContactId, bool IsActive);
