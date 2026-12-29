using System.Globalization;

namespace Portaqor.Testing;

/// <summary>An error answer of the Web API. Codes and texts were observed on Mirage or are documented by Microsoft.</summary>
internal sealed class DataverseError : Exception
{
    public DataverseError(int status, string code, string message) : base(message)
    {
        Status = status;
        Code = code;
    }

    public int Status { get; }
    public string Code { get; }

    public static DataverseError NotFound(string table, Guid id) => new(404, "0x80040217", $"Entity '{table}' With Id = {id} Does Not Exist");
    public static DataverseError KeyNotFound(string table) =>
        new(404, "0x80060891", $"A record with the specified key values does not exist in {table} entity");
    public static DataverseError Syntax(string message = "Bad Request - Error in query syntax.") => new(400, "0x80060888", message);
    public static DataverseError NoSegment(string segment) => new(404, "0x80060888", $"Resource not found for the segment '{segment}'.");
    public static DataverseError NoProperty(string property, string type) =>
        new(400, "0x80060888", $"Could not find a property named '{property}' on type 'Microsoft.Dynamics.CRM.{type}'.");
    public static DataverseError NoResource(string address) =>
        new(404, "", $"No HTTP resource was found that matches the request URI '{address}'.");
    public static DataverseError Payload(string set, string message) =>
        new(400, "0x80048d19", $"Error identified in Payload provided by the user for Entity :'{set}', For more information on this error " +
            $"please follow this help link https://go.microsoft.com/fwlink/?linkid=2195293  ---->  InnerException : {message}");
    public static DataverseError Exists() => new(412, "0x80040237", "A record with matching key values already exists.");
    public static DataverseError KeyViolated(KeyModel key, string columns) => new(412, "0x80060892",
        $"Entity Key {key.SchemaName.ToLowerInvariant()} violated. A record with the same value for {columns} already exists. A duplicate record " +
        "cannot be created. Select one or more unique values and try again.");
    public static DataverseError Version() =>
        new(412, "0x80060882", "The version of the existing record doesn't match the RowVersion property provided.");
    public static DataverseError Condition(string message) => new(400, "0x80040203", message);
    public static DataverseError MissingPrivilege(Principal user, string privilege, string? table) => new(403, "0x80040220",
        $"Principal user (Id={user.Id}, type=8, roleCount={user.RoleCount}, privilegeCount={user.PrivilegeCount}, accessMode=4), is missing " +
        $"{privilege} privilege (Id={StableId.For(privilege)})" + (table is null ? "" : $" on OTC=0 for entity '{table}' (LocalizedName='{table}')") +
        $". context.Caller={user.Id}. Consider adding missing privilege to one of the principal (user/team) roles for the request to succeed.");
    public static DataverseError NoPortalPrivilege(Guid user) => new(403, "0x8004d24b", $"The caller may not act as the user with SystemUserId={user}.");
    public static DataverseError NoActingPrivilege(Guid user) => new(403, "0x8004a110",
        $"The caller does not have the privilege prvActOnBehalfOfAnotherUser to act as the user with Id = {user}.");
    public static DataverseError MissingRight(Principal user, string right, string table, Guid id) => new(403, "0x80048306",
        $"SecLib::CheckPrivilege failed. User: {user.Id} does not have {right} right(s) for record with id {id} of entity {table}.");

    /// <summary>A request the fake does not know. It must be loud: a test that relies on it needs this library extended.</summary>
    public static DataverseError NotSimulated(string what) => new(501, "0x8006088a", $"FakeDataverse does not simulate {what}.");
}
