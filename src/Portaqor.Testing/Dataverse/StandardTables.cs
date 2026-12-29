namespace Portaqor.Testing;

/// <summary>The part of Microsoft's standard tables that Portaqor and its tests use.</summary>
internal static class StandardTables
{
    public static void Add(FakeDataverse d)
    {
        d.Table("BusinessUnit", t => { }, name: "Name", organizationOwned: true).PrivilegeName = "BusinessUnit";
        d.Table("Organization", t => t.Integer("MaxUploadFileSize").Memo("BlockedAttachments", 1_000_000).Memo("BlockedMimeTypes", 1_000_000)
            .Memo("AllowedMimeTypes", 1_000_000).Integer("ExpireChangeTrackingInDays").Boolean("IsAuditEnabled"), name: "Name", organizationOwned: true)
            .PrivilegeName = "Organization";
        d.Table("SystemUser", t => t.Text("DomainName", 1024).Text("InternalEMailAddress").Boolean("IsDisabled", "Enabled", "Disabled")
            .Integer("AccessMode").Guid("ApplicationId").Guid("AzureActiveDirectoryObjectId")
            .Choice("SystemManagedUserType", (0, "Entra User"), (1, "C2 User"), (2, "Impersonable Stub User"), (3, "Agentic User"), (4, "Non Licensed User"))
            .Lookup("BusinessUnitId", "businessunit", "business_unit_system_users", "businessunitid"),
            name: "FullName", organizationOwned: true).PrivilegeName = "User";
        d.Table("Team", t => t.Integer("TeamType").Boolean("IsDefault").Guid("AzureActiveDirectoryObjectId"), name: "Name", organizationOwned: true).PrivilegeName = "Team";
        d.Table("Role", t => t.Lookup("BusinessUnitId", "businessunit", "business_unit_roles", "businessunitid")
            .Lookup("ParentRootRoleId", "role", "role_parent_root_role", "parentrootroleid").Guid("RoleTemplateId"), name: "Name", organizationOwned: true)
            .PrivilegeName = "Role";
        d.ManyToMany("systemuserroles_association", "systemuser", "role", "systemuserroles", "systemuserrolescollection");
        d.ManyToMany("teamroles_association", "team", "role", "teamroles", "teamrolescollection");
        d.ManyToMany("teammembership_association", "team", "systemuser", "teammembership", "teammemberships");

        d.Table("Account", t => t.Text("AccountNumber", 20).Text("EMailAddress1")
            .Lookup("ParentAccountId", "account", "account_parent_account", "parentaccountid", "account_parent_account", hierarchical: true), name: "Name");
        d.Table("Contact", t => t.Text("FirstName", 50).Text("LastName", 50).Text("EMailAddress1").Text("MobilePhone", 50).Text("Telephone1", 50)
            .Lookup("ParentCustomerId", "account", "contact_customer_accounts", "parentcustomerid_account", "contact_customer_accounts")
            .Lookup("ParentCustomerId", "contact", "contact_customer_contacts", "parentcustomerid_contact", "contact_customer_contacts")
            .Text("adx_Identity_Username").Text("adx_Identity_PasswordHash", 128).Text("adx_Identity_SecurityStamp").Boolean("adx_Identity_LogonEnabled"),
            name: "FullName");
        d.Tables["account"].Lookup("PrimaryContactId", "contact", "account_primary_contact", "primarycontactid", "account_primary_contact");
        d.Table("Annotation", t => t.Memo("NoteText", 100_000).Text("FileName", 255).Text("MimeType", 256).Integer("FileSize").Boolean("IsDocument")
            .Memo("DocumentBody", int.MaxValue).Text("ObjectTypeCode", 64).ReadOnly("filesize", "objecttypecode"), name: "Subject", nameLength: 500).PrivilegeName = "Note";
        d.Tables["account"].Notes("Account_Annotation");
        d.Tables["contact"].Notes("Contact_Annotation");
    }

    /// <summary>Columns that Dataverse adds to every table.</summary>
    public static void AddCommonColumns(TableModel table, bool organizationOwned)
    {
        table.Lookup("CreatedBy", "systemuser", navigation: "createdby").DateTime("CreatedOn").Lookup("CreatedOnBehalfBy", "systemuser", navigation: "createdonbehalfby")
            .Lookup("ModifiedBy", "systemuser", navigation: "modifiedby").DateTime("ModifiedOn").Lookup("ModifiedOnBehalfBy", "systemuser", navigation: "modifiedonbehalfby")
            .Integer("ImportSequenceNumber").DateTime("OverriddenCreatedOn").Integer("TimeZoneRuleVersionNumber").Integer("UTCConversionTimeZoneCode").BigInt("VersionNumber")
            .With("StateCode", ColumnType.State, c => c.Labels = new Dictionary<int, string> { [0] = "Active", [1] = "Inactive" })
            .With("StatusCode", ColumnType.Status, c => c.Labels = new Dictionary<int, string> { [1] = "Active", [2] = "Inactive" })
            .ReadOnly("createdby", "createdon", "createdonbehalfby", "modifiedby", "modifiedon", "modifiedonbehalfby", "versionnumber");
        if (organizationOwned)
        {
            // On "organization" itself that column is the primary key.
            if (table.Name != "organization") table.Lookup("OrganizationId", "organization", navigation: "organizationid").ReadOnly("organizationid");
            return;
        }
        table.Lookup("OwnerId", "systemuser", navigation: "ownerid").Lookup("OwnerId", "team", navigation: "ownerid")
            .Lookup("OwningUser", "systemuser", navigation: "owninguser").Lookup("OwningTeam", "team", navigation: "owningteam")
            .Lookup("OwningBusinessUnit", "businessunit", navigation: "owningbusinessunit").ReadOnly("owninguser", "owningteam", "owningbusinessunit");
    }
}
