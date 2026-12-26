using System.Collections.Frozen;

namespace Portaqor.Definitions;

/// <summary>Tables and columns that never pass through Portaqor. Checked at startup and before every request.</summary>
internal static class ProtectedNames
{
    private static readonly FrozenSet<string> Tables = FrozenSet.Create(
        StringComparer.Ordinal,
        "adx_externalidentity", "adx_invitation", "adx_invitationredemption", "adx_inviteredemption", "adx_setting", "adx_sitesetting",
        "adx_webrole", "adx_webrole_contact", "adx_webrole_account", "adx_entitypermission", "adx_entitypermission_webrole",
        "adx_columnpermission", "adx_columnpermissionprofile", "role", "systemuserroles", "teamroles", "teammembership",
        "principalobjectaccess", "fieldsecurityprofile", "environmentvariablevalue", "connectionreference", "serviceendpoint",
        "sdkmessageprocessingstep", "sdkmessageprocessingstepsecureconfig", "workflow", "pluginassembly", "webresource");

    /// <summary>
    /// Never read or written by consumer code, also not with the application user's rights. The input is the logical name after
    /// mapping.
    /// </summary>
    public static bool IsSecretColumn(string table, string column) => table == "contact"
        && (column.StartsWith("adx_identity_", StringComparison.Ordinal)
            || column is "adx_confirmremovepassword" or "adx_createdbyipaddress" or "adx_modifiedbyipaddress");

    /// <summary>Never the table, a joined table or a link target of a registration.</summary>
    public static bool IsHiddenTable(string table) =>
        Tables.Contains(table) || table.StartsWith("powerpage", StringComparison.Ordinal) || table.StartsWith("mspp_", StringComparison.Ordinal);

    /// <summary>Tables of staff and teams: only their name may be read, and only through a join.</summary>
    public static bool IsStaffTable(string table) => table is "systemuser" or "team";

    /// <summary>The one readable column of a staff table.</summary>
    public static bool IsStaffName(string table, string column) => (table, column) is ("systemuser", "fullname") or ("team", "name");
}
