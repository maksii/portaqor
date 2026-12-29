using System.Reflection;
using Microsoft.Extensions.Logging;
using Portaqor.Hosting;

namespace Portaqor.IntegrationTests.Logs;

/// <summary>
/// Which lines of Portaqor carry environment, site and originator, and from where. A line has them as values of its own, or it is named here. A new line that
/// does neither fails <see cref="LogContextTests"/>, and a line of <see cref="OfACall"/> that is written without the scope of a call fails the test whose
/// log it is in.
/// </summary>
internal static class LogContexts
{
    public static readonly string[] Names = ["Environment", "Site", "Originator"];

    /// <summary>Written while Portaqor works for a call, so the scope of the call gives the three values.</summary>
    public static readonly IReadOnlySet<string> OfACall = new HashSet<string>
    {
        "AccessControl.LogDecision",
        "AccessControl.LogScopeFailed",
        "EvaluatorRunner.LogFailed",
        "CatchUpWork.LogOtherOrganization",
        "CheckedNewRows.LogRefusedRows",
        "DataverseFactory.LogUse",
        "EchoLog.CheckFailed",
        "EchoLog.Refused",
        "FileOperations.LogPlaceholders",
        "HookEndpoints.LogReceived",
        "HookEndpoints.LogOtherEvent",
        "HookEndpoints.LogOwnChange",
        "HookEndpoints.LogFailed",
        "HookWork.LogInput",
        "JobAccess.LogUndecided",
        "JobAttempt.LogInput",
        "JobAttempt.LogDeaf",
        "JobAttempt.LogAccessUnknown",
        "JobAttempt.LogLost",
        "JobAttempt.LogNotStored",
        "JobAttempt.LogStoredBefore",
        "JobRun.LogStep",
        "JobRun.LogStartUnclear",
        "JobRun.LogNoAnswer",
        "JobRun.LogMarkStays",
        "OperationRun.LogNoAudit",
        "PageRun.LogFields",
        "PageRun.LogNoFields",
        "ProgressReports.LogFailed",
        "RequestKeys.LogKept",
        "ServiceHandler.LogFailed",
        "ServiceHandler.LogAnswered",
        "ServiceHandler.LogUnanswered",
        "WebhookWork.LogBadSecret",
        "WebhookWork.LogPaused",
    };

    /// <summary>About an environment and no one portal of it.</summary>
    public static readonly IReadOnlySet<string> OfAnEnvironment = new HashSet<string>
    {
        "DataverseClient.LogPause",
        "DataverseClient.LogQuery",
        "DataverseClient.LogText",
        "DataverseTokens.LogFailed",
        "FactRefresher.LogFailed",
        // "-" where what staff should know is about no one environment or portal.
        "Notices.LogNotice",
        "AdminEndpoints.LogForeign",
        "AdminEndpoints.LogUnavailable",
        "AdminEndpoints.LogFailed",
        "StaffRoles.LogUnknown",
        "DataEndpoints.LogRefused",
        "DataEndpoints.LogNoRole",
        "StaffSignIn.LogSignedIn",
        "StaffSignIn.LogNoRole",
        "StaffSignIn.LogFailed",
    };

    /// <summary>About the instance or what all portals share: the start, PostgreSQL, the connections.</summary>
    public static readonly IReadOnlySet<string> OfTheInstance = new HashSet<string>
    {
        "AccessControl.LogClearFailed",
        "AutomaticUpgrade.LogLine",
        "ChangeListener.LogListening",
        "ChangeListener.LogLost",
        "ChangeSignal.LogNotSent",
        "ChangeSignal.LogBroken",
        "ChangeSignal.LogSubscriberFailed",
        "ConnectionGate.LogFull",
        "DatabaseMetrics.LogFailed",
        "EchoLog.ReadFailed",
        "EchoLog.ReadsAgain",
        "EchoLog.Delayed",
        "EchoLog.InTime",
        "EchoLog.HistoryChanged",
        "EchoLog.WatchFailed",
        "InstanceService.LogFailed",
        "JobEngine.LogFailed",
        "JobEngine.LogFoundLost",
        "JournalWriter.LogFailed",
        "JournalWriter.LogDropped",
        "JournalWriter.LogLost",
        "LogSwitchReader.LogFailed",
        "PortalKeyWatch.LogFailed",
        "PostgresDatabase.LogLost",
        "PostgresDatabase.LogWorks",
        "PostgresDatabase.LogReplaced",
        "PostgresDatabase.LogRefused",
        // A batch can span sites and contacts. Shutdown removes all leases for the instance.
        "PresenceWriter.LogFailure",
        "RetentionRunner.LogFailed",
        "ScheduleRunner.LogFailed",
        "ServiceChannel.LogBreak",
        "ServiceChannel.LogWorks",
        "StartupService.LogNote",
        "StartupService.LogOpen",
        "StartupService.LogReady",
        "UnitOfWork.LogRepeat",
        "UnitOfWork.LogOutage",
        "UnitOfWork.LogActionFailed",
        "WriteRules.LogAccessColumn",
        "WriteRules.LogStampColumn",
    };

    /// <summary>All lines of the product, by class and method.</summary>
    public static readonly IReadOnlyList<(string Name, string Message, IReadOnlyList<string> Parameters)> Lines = [.. new[] { typeof(PortaqorBuilder).Assembly, typeof(global::Portaqor.Admin.AdminExtensions).Assembly }
        .SelectMany(assembly => assembly.GetTypes())
        .SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        .Select(method => (Method: method, Line: method.GetCustomAttribute<LoggerMessageAttribute>()))
        .Where(found => found.Line is not null)
        .Select(found => ($"{found.Method.DeclaringType!.Name}.{found.Method.Name}", found.Line!.Message, (IReadOnlyList<string>)[.. found.Method.GetParameters().Select(parameter => parameter.Name!)]))];

    private static readonly ILookup<string, string> ByMessage = Lines.ToLookup(line => line.Message, line => line.Name);

    /// <summary>What a written line misses. Null when nothing does.</summary>
    public static string? Missing(object? state, IExternalScopeProvider scopes)
    {
        if (state is not IReadOnlyList<KeyValuePair<string, object?>> values) return null;
        var message = values.FirstOrDefault(value => value.Key == "{OriginalFormat}").Value as string;
        if (message is null || !ByMessage[message].Any(OfACall.Contains)) return null;
        var found = new HashSet<string>(values.Select(value => value.Key), StringComparer.Ordinal);
        scopes.ForEachScope((scope, all) =>
        {
            if (scope is IEnumerable<KeyValuePair<string, object?>> named) all.UnionWith(named.Select(value => value.Key));
        }, found);
        return Names.All(found.Contains) ? null : $"{string.Join(", ", ByMessage[message])} was written without {string.Join(", ", Names.Where(name => !found.Contains(name)))}";
    }
}
