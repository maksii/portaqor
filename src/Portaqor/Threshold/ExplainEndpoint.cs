using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Files;
using Portaqor.Hosting;
using Portaqor.Pipeline;

namespace Portaqor.Threshold;

/// <summary>
/// <c>POST /v1/{site}/explain/{operation}</c>: why the caller may or may not run an operation with this input. It exists only in the environment
/// "Development", because the answer names permissions and steps that a page must not know.
/// </summary>
internal sealed class ExplainEndpoint(IPageEdge edge, IAccessControl access, Registrations registrations, UnknownNames unknown, IHostEnvironment environment) : IEndpointModule
{
    public void Map(IEndpointRouteBuilder endpoints)
    {
        if (!environment.IsDevelopment()) return;
        endpoints.MapPost("/v1/{site}/explain/{operation}", (HttpContext http, string operation) =>
        {
            var definition = registrations.Operations.GetValueOrDefault(operation);
            var name = definition is null ? "explain" : $"explain {definition.Name}";
            return edge.RunAsync(http, new PageRoute(CallKind.Operation, name, site => definition?.Sites.Contains(site) == true ? definition : null, Hint: unknown.OfOperation(operation)), async (caller, cancellationToken) =>
            {
                var input = await caller.ReadAsync(definition!.Input, cancellationToken);
                var request = AccessRequest.ForStart(caller.Call, definition, input);
                var notes = Notes(definition, request, input);
                var lines = await access.ExplainOperationAsync(request, notes, NotAsked(definition), Updates(definition), cancellationToken);
                await http.Response.WriteAsJsonAsync(new { explanation = lines }, cancellationToken);
            });
        });
    }

    /// <summary>What <see cref="FileOperations"/> asks about the notes after the rule of the operation. Null for every other operation.</summary>
    private AccessRequest? Notes(OperationDefinition definition, AccessRequest request, object input)
    {
        if (!definition.IsFileAction) return null;
        var (files, action) = registrations.Files.Values.SelectMany(files => files.Notes.Keys.Select(action => (files, action)))
            .Single(entry => definition.Name == $"{entry.files.Name}.{entry.action.ToString().ToLowerInvariant()}");
        return request with { Rules = files.Notes[action], RecordId = files.NotesByPortal ? (input as FileInput)?.FileId : request.RecordId, Input = input };
    }

    /// <summary>The table whose rows the operation updates. A file operation updates a note when it replaces the file.</summary>
    private static string? Updates(OperationDefinition definition) =>
        definition.IsFileAction ? definition.Name.EndsWith(".replace", StringComparison.Ordinal) ? DataRules.Notes : null
        : definition.Data.Named.HasFlag(Privilege.Write) ? definition.Data.Table : null;

    private static string NotAsked(OperationDefinition definition) => definition.IsFileAction
        ? "the file itself (name, type and size), whether the page may see this note and who uploaded it, and what Dataverse answers when it is written."
        : "what happens while the handler runs. Rows that it writes, links or deletes are checked then, with their new values, and so are the jobs that it starts. The handler and Dataverse can refuse, too.";
}
