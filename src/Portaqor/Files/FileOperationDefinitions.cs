using System.Collections.Frozen;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Files;

/// <summary>Makes a normal operation for each file action, so the pipeline has no special case for files.</summary>
internal static class FileOperationDefinitions
{
    /// <summary>Name of the operation for this action.</summary>
    public static string NameOf(FilesDefinition files, FileActions action) => $"{files.Name}.{action.ToString().ToLowerInvariant()}";

    public static OperationDefinition Create(
        FilesDefinition files, FileActions action, CallDraft draft, FrozenSet<SiteRuntime> sites, PortaqorSettings settings, Func<Type, bool> discards) => action switch
        {
            FileActions.List => Create<FileListInput, FilePage>(files, action, draft, sites, settings, discards, input => input.RecordId, async (operations, context, input, cancellationToken) =>
                await operations.ListAsync(context.Call, files, input, cancellationToken)),
            FileActions.Upload => Create<FileUploadInput, FileInfo>(files, action, draft, sites, settings, discards, input => input.RecordId, async (operations, context, _, cancellationToken) =>
                await operations.UploadAsync(context.Call, files, cancellationToken)),
            FileActions.Download => Create<FileInput, OutgoingFile>(files, action, draft, sites, settings, discards, input => input.RecordId, async (operations, context, input, cancellationToken) =>
                await operations.DownloadAsync(context.Call, files, input, cancellationToken)),
            FileActions.Replace => Create<FileInput, FileInfo>(files, action, draft, sites, settings, discards, input => input.RecordId, async (operations, context, input, cancellationToken) =>
                await operations.ReplaceAsync(context.Call, files, input, cancellationToken)),
            FileActions.Delete => Create<FileInput, None>(files, action, draft, sites, settings, discards, input => input.RecordId, async (operations, context, input, cancellationToken) =>
            {
                await operations.DeleteAsync(context.Call, files, input, cancellationToken);
                return None.Value;
            }),
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
        };

    private static OperationDefinition Create<TInput, TResult>(
        FilesDefinition files,
        FileActions action,
        CallDraft draft,
        FrozenSet<SiteRuntime> sites,
        PortaqorSettings settings,
        Func<Type, bool> discards,
        Func<TInput, Guid> recordId,
        Func<IFileOperations, PortaqorContext, TInput, CancellationToken, Task<object?>> run)
    {
        var name = NameOf(files, action);
        var takesFile = action is FileActions.Upload or FileActions.Replace;
        var readOnly = action is FileActions.List or FileActions.Download;
        var changeScope = readOnly ? null : draft.ChangeScope;
        return new OperationDefinition
        {
            Name = name,
            Sites = sites,
            Data = new DataRules
            {
                Label = $"operation {name}",
                Rule = draft.Rule!,
                Target = TargetKind.Record,
                Table = files.Table,
                MaxRecordAge = files.Notes[action].MaxRecordAge,
                // A note is a child of the record, as a new row is of its parent, so the record needs Append. Rules without privileges ignore it.
                Named = action is FileActions.Upload && (draft.Rule!.Contains<BaselineRule>() || draft.Rule.Contains<PathRule>())
                    ? Privilege.Read | Privilege.Append
                    : Privilege.Read,
                Also = draft.Also ?? Privilege.None,
            },
            RecordId = input => recordId((TInput)input),
            MaxDecisionAge = draft.MaxDecisionAge ?? settings.MaxDecisionAge,
            BodyLimit = (draft.BodyKb ?? settings.Limits.BodyKb) * 1024,
            PerMinute = draft.PerMinute ?? settings.Limits.PerMinute,
            TimeLimit = draft.TimeLimit ?? (action is FileActions.Upload or FileActions.Replace or FileActions.Download ? TimeSpan.FromMinutes(10) : settings.Limits.Duration),
            AuditRequired = draft.AuditRequired,
            Notes = (draft.Owner.Notes ?? AuditLimits.Default).Tighten(draft.NoteLimits),
            FailureDisclosure = draft.FailureDisclosure,
            Public = null,
            File = takesFile ? files.File : null,
            Logs = null,
            Input = new InputContract(typeof(TInput)),
            Result = new OutputContract(typeof(TResult)),
            Handler = async (context, input, cancellationToken) =>
            {
                var result = await run(context.Call.Services.GetRequiredService<IFileOperations>(), context, (TInput)input, cancellationToken);
                // Save the hint with the result of the operation. Replaying a request key skips this handler.
                if (changeScope is not null) await context.Live.ChangedAsync(changeScope, recordId((TInput)input), cancellationToken);
                return result;
            },
            ReadOnly = readOnly,
            ResultLifetime = typeof(TResult) == typeof(None) ? null : draft.ReplayFor,
            DiscardsResult = discards(typeof(TResult)),
            IsFileAction = true,
            ExpectsVersion = null,
        };
    }
}
