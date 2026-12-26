namespace Portaqor.Admin;

/// <summary>Turns on the staff page.</summary>
public static class AdminExtensions
{
    /// <summary>
    /// Adds the staff page. <c>MapPortaqor</c> maps it at <c>/admin</c>. Entra ID settings are read from
    /// <c>Portaqor:Admin</c>; without them startup fails.
    /// </summary>
    public static void AddAdmin(this PortaqorBuilder portaqor)
    {
        ArgumentNullException.ThrowIfNull(portaqor);
        if (portaqor.HasAdmin) throw new InvalidOperationException("AddAdmin was called before.");
        portaqor.HasAdmin = true;
        AdminSetup.Add(portaqor.Services);
    }
}
