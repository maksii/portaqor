using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Portaqor.Configuration;
using Portaqor.Tether;

namespace Portaqor.Admin;

/// <summary>What a person may do on the staff page. Null everywhere means: not open it.</summary>
internal enum StaffRole
{
    /// <summary>See everything, change nothing.</summary>
    Viewer,

    Admin,
}

/// <summary>Asks Dataverse for the role of a person. Singleton, safe for concurrent use.</summary>
internal sealed partial class StaffRoles(
    IApplicationConnection dataverse, SiteRegistry sites, PortaqorSettings settings, TimeProvider time, ILogger<StaffRoles> logger)
{
    // A person waits for this with every page while Dataverse is away.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(15);

    // Written without a lock: at worst two people ask.
    private long _silentSince = long.MinValue;

    /// <summary>
    /// The role that this person has now in the primary environment, directly or through a team. Null for a person without an enabled user or
    /// without one of the two roles. Throws <see cref="ErrorCode.Unavailable"/> when Dataverse does not say it, and then nobody asks for some seconds.
    /// </summary>
    /// <remarks>
    /// The user is found with a filter, because an address with the key would create a missing one. Roles are compared by the ID of the root
    /// role: Dataverse copies a role into every business unit, and anybody who makes roles can choose a name.
    /// </remarks>
    public async Task<StaffRole?> FindAsync(Guid objectId, CancellationToken cancellationToken)
    {
        var silent = Volatile.Read(ref _silentSince);
        if (silent != long.MinValue && time.GetElapsedTime(silent) < Pause) throw new PortaqorException(ErrorCode.Unavailable, "Dataverse did not answer a moment ago.");
        using var end = new CancellationTokenSource(Patience, time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, end.Token);
        try
        {
            var user = FetchQuery.From("systemuser").Select("systemuserid").Where("azureactivedirectoryobjectid", Comparison.Equal, objectId).Where("isdisabled", Comparison.Equal, false);
            var users = dataverse.QueryAsync(sites.Primary, user, DataversePurpose.Pages, limit.Token);
            var roles = dataverse.FindRootRolesAsync(sites.Primary, objectId, limit.Token);
            await Task.WhenAll(users, roles).WaitAsync(limit.Token);
            if ((await users).Count == 0) return null;
            var found = await roles;
            return found.Contains(settings.Admin!.AdminRoleId) ? StaffRole.Admin : found.Contains(settings.Admin.ViewerRoleId) ? StaffRole.Viewer : null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Whatever went wrong, the role is not known. A mistake in the settings looks the same to staff, and the log has the reason.
            Volatile.Write(ref _silentSince, time.GetTimestamp());
            LogUnknown(logger, exception.GetType().Name, (exception as PortaqorException)?.Message, sites.Primary.Name, $"staff:{objectId:D}");
            throw new PortaqorException(ErrorCode.Unavailable, "The role of a staff member could not be read from Dataverse.", exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The role of a staff member could not be read from Dataverse: {Type} {Reason} {Environment}/-, {Originator}.")]
    private static partial void LogUnknown(ILogger logger, string type, string? reason, string environment, string originator);
}
