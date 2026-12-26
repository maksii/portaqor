using System.Xml.Linq;
using Portaqor.Configuration;
using Portaqor.TestKit;

namespace Portaqor.Tests.Deploy;

/// <summary>The unpacked solution in <c>deploy/dataverse-solution</c>, as an administrator imports it.</summary>
public sealed class DataverseSolutionTests
{
    private static readonly string Folder = Repository.PathOf("deploy", "dataverse-solution");

    private static readonly Dictionary<string, (Guid Id, string[] Privileges)> Roles = Directory.GetFiles(Path.Combine(Folder, "Roles"), "*.xml")
        .Select(file => XDocument.Load(file).Root!)
        .ToDictionary(
            role => (string)role.Attribute("name")!,
            role => (Guid.Parse((string)role.Attribute("id")!),
                role.Descendants("RolePrivilege").Select(privilege =>
                {
                    // The one exception: the state of an alternate key is asked, and no job of another user is read for that.
                    Assert.Equal((string)privilege.Attribute("name")! == "prvReadAsyncOperation" ? "Basic" : "Global", (string)privilege.Attribute("level")!);
                    return (string)privilege.Attribute("name")!;
                }).ToArray()));

    /// <summary>The two staff roles have no business rights, and their IDs are the defaults of the settings. A solution keeps the ID of a role everywhere.</summary>
    [Fact]
    public void The_staff_roles_have_no_rights_and_the_IDs_that_the_settings_expect()
    {
        Assert.Equal((AdminSettings.AdminRole, AdminSettings.ViewerRole), (Roles["Portaqor Admin"].Id, Roles["Portaqor Viewer"].Id));
        Assert.Empty(Roles["Portaqor Admin"].Privileges);
        Assert.Empty(Roles["Portaqor Viewer"].Privileges);
    }

    [Fact]
    public void The_service_role_only_reads_what_is_listed()
    {
        Assert.Equal(["Portaqor Act For Contacts", "Portaqor Admin", "Portaqor Service", "Portaqor Viewer"], Roles.Keys.Order(StringComparer.Ordinal));
        // Acting as a user is a role of its own, so that no environment without enhanced authorization has to give it.
        Assert.Equal(["prvActOnBehalfOfAnotherUser", "prvPortalApplication"], Roles["Portaqor Act For Contacts"].Privileges.Order(StringComparer.Ordinal));
        Assert.Equal(
            ["prvReadAccount", "prvReadAsyncOperation", "prvReadAttribute", "prvReadContact", "prvReadEntity", "prvReadOrganization", "prvReadRecordFilter", "prvReadRelationship", "prvReadRole", "prvReadTeam",
                "prvReadUser", "prvReadadx_entitypermission", "prvReadadx_sitesetting", "prvReadadx_webrole", "prvReadadx_website", "prvReadpowerpagecomponent", "prvReadpowerpagesite",
                "prvReadpowerpagesusermapping"],
            Roles["Portaqor Service"].Privileges.Order(StringComparer.Ordinal));
    }

    /// <summary>A role that the solution does not name is not imported.</summary>
    [Fact]
    public void The_solution_names_every_role_and_nothing_else()
    {
        var solution = XDocument.Load(Path.Combine(Folder, "Other", "Solution.xml")).Root!;

        var components = solution.Descendants("RootComponent").ToList();

        Assert.All(components, component => Assert.Equal("20", (string)component.Attribute("type")!));
        Assert.Equal(Roles.Values.Select(role => role.Id).Order(), components.Select(component => Guid.Parse((string)component.Attribute("id")!)).Order());
    }
}
