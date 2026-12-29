using Microsoft.AspNetCore.Routing;

namespace Portaqor.Hosting;

/// <summary>
/// The routes of one module. Registered in DI and mapped by <c>MapPortaqor</c>, only on an instance that answers HTTP calls.
/// </summary>
internal interface IEndpointModule
{
    void Map(IEndpointRouteBuilder endpoints);
}

/// <summary>A command of the service executable. Registered in DI. The host is built but not started.</summary>
internal interface IPortaqorCommand
{
    /// <summary>The first argument, such as <c>work</c>.</summary>
    string Name { get; }

    /// <summary>One line for each form, for the help text.</summary>
    IReadOnlyList<string> Usage { get; }

    /// <remarks>
    /// <c>arguments</c>: Those after the name. For wrong ones throw <see cref="CommandUsageException"/>.<br/>
    /// <c>output</c>: For the result. Messages about errors are written by the caller.
    /// </remarks>
    /// <returns>The exit code of the process: 0 for success.</returns>
    Task<int> RunAsync(IReadOnlyList<string> arguments, TextWriter output, CancellationToken cancellationToken);
}

/// <summary>The arguments of a command are wrong. The help text follows the message.</summary>
internal sealed class CommandUsageException(string message) : Exception(message);

/// <summary>
/// Looks for what ends on a date, such as a certificate, and tells <see cref="Notices"/>. It runs when the service is ready and then every hour, so
/// staff are warned also when no instance is restarted. It must not throw.
/// </summary>
internal interface IExpiryWatch
{
    void Look();
}

/// <summary>Whether something outside works, for <c>/health/dependencies</c>. Registered in DI by Storage and Tether.</summary>
internal interface IDependencyHealth
{
    /// <summary><c>postgresql</c>, <c>dataverse</c> or <c>staff-sign-in</c>. Several with one name count as one, and the worst answer is shown.</summary>
    string Name { get; }

    /// <summary>False when the settings do not use it. Then it is not shown at all.</summary>
    bool IsUsed => true;

    /// <summary>From what the module knows already or a quick question. An exception means no.</summary>
    ValueTask<bool> IsAvailableAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Numbers for the staff page, such as remaining requests or parallel calls. Storage writes them into <c>instance.health</c>. The
    /// public address never shows them.
    /// </summary>
    IReadOnlyDictionary<string, long> Usage { get; }
}

/// <summary>
/// What this process did in the last minutes, for the overview of every instance. Storage writes it into <c>instance.activity</c> every 15 seconds
/// and at the end. Counts and times only: no contact, reference or content.
/// </summary>
internal interface IInstanceActivity
{
    /// <summary>Its place in the column.</summary>
    string Name { get; }

    /// <summary>Written as JSON with camel case names. Null when there is nothing to tell yet.</summary>
    object? Read();
}
