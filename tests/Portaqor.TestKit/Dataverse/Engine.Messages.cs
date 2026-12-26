using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Portaqor.TestKit;

/// <summary>Functions, and the messages that move files of notes in blocks.</summary>
internal sealed partial class Engine
{
    private const int LargestBlock = 4 * 1024 * 1024;
    private readonly Dictionary<string, (Guid? Note, Dictionary<string, byte[]> Blocks)> _uploads = [];
    private readonly Dictionary<string, byte[]> _downloads = [];

    private JsonObject Result(string type) => new() { ["@odata.context"] = $"{d.Api}$metadata#Microsoft.Dynamics.CRM.{type}Response" };

    private ApiResponse Function(ApiRequest request, string name, string? arguments)
    {
        var result = Result(name);
        switch (name)
        {
            case "WhoAmI":
                result["BusinessUnitId"] = d.BusinessUnitId.ToString("D");
                result["UserId"] = request.Principal.Id.ToString("D");
                result["OrganizationId"] = d.OrganizationId.ToString("D");
                return ApiResponse.Json(result);
            case "RetrieveVersion":
                result["Version"] = "9.2.26111.00000";
                return ApiResponse.Json(result);
            case "RetrieveRolePrivilegesRole":
                return RolePrivileges(request, arguments, result);
            default:
                if (arguments?.Split('=', 2) is not ["DirectoryObjectId", var text] || !Guid.TryParse(text, out var objectId)) throw DataverseError.Syntax();
                var user = d.Store.All("systemuser").FirstOrDefault(u => u["azureactivedirectoryobjectid"] is Guid id && id == objectId);
                // Observed: a directory object that Dataverse cannot find is an error, not a person without roles.
                if (user is null) throw new DataverseError(400, "0x80041d28", $"The User Object Id ({objectId}) does not exist. Ensure User account exists in AAD or Microsoft Entra ID.");
                var roles = d.RoleIdsOf(user.Id).Select(id => d.Store.Find("role", id)).OfType<DataverseRow>();
                return ApiResponse.Json(new JsonObject
                {
                    ["@odata.context"] = $"{d.Api}$metadata#roles",
                    ["value"] = new JsonArray([.. Select(roles, request.Query).Select(r => (JsonNode)Write(request, r, request.Query))]),
                });
        }
    }

    private ApiResponse RolePrivileges(ApiRequest request, string? arguments, JsonObject result)
    {
        if (!request.Principal.Has("prvReadRole")) throw DataverseError.MissingPrivilege(request.Principal, "prvReadRole", "role");
        if (arguments?.Split('=', 2) is not ["RoleId", var text] || !Guid.TryParse(text, out var role)) throw DataverseError.Syntax();
        if (d.Store.Find("role", role) is null) throw DataverseError.NotFound("role", role);
        var entries = d.PortalPrivileges.GetValueOrDefault(role)
            ?? [.. d.RolePrivilegesOf(role).Order(StringComparer.Ordinal).Select(name => new PortalPrivilege(name, "Global", null))];
        result["RolePrivileges"] = new JsonArray([.. entries.Select(entry => (JsonNode)new JsonObject
        {
            ["Depth"] = entry.Depth, ["PrivilegeId"] = StableId.For(entry.Name).ToString("D"), ["BusinessUnitId"] = d.BusinessUnitId.ToString("D"),
            ["PrivilegeName"] = entry.Name, ["RecordFilterId"] = (entry.RecordFilter ?? Guid.Empty).ToString("D"),
        })]);
        return ApiResponse.Json(result);
    }

    private ApiResponse UserFunction(ApiRequest request, Target target, string call)
    {
        var (name, arguments) = Segment(call);
        var user = new Principal(d, target.Require().Id, null);
        JsonObject Privilege(string privilege) => new()
        {
            ["Depth"] = "Global", ["PrivilegeId"] = StableId.For(privilege).ToString("D"), ["BusinessUnitId"] = d.BusinessUnitId.ToString("D"), ["PrivilegeName"] = privilege,
        };
        var result = Result(name);
        switch (name)
        {
            case "RetrievePrincipalAccess":
                var parameter = arguments?.Split('=', 2) is ["Target", var alias] ? request.Query.GetValueOrDefault(alias) ?? alias : throw DataverseError.Syntax();
                var address = (string?)(JsonNode.Parse(parameter) as JsonObject)?["@odata.id"] ?? throw DataverseError.Syntax();
                var row = ResolveAddress(address).Require();
                if (!row.Table.UserOwned) throw new DataverseError(400, "0x80040800", $"The entity {row.Table.Name} is not user owned.");
                var rights = new[] { Rights.Read, Rights.Write, Rights.Append, Rights.AppendTo, Rights.Create, Rights.Delete }
                    // The right to create belongs to the table, so it appears on every row.
                    .Where(right => right == Rights.Create ? user.Has(right, row.Table) : user.May(right, row)).Select(right => $"{right}Access").ToList();
                result["AccessRights"] = rights.Count == 0 ? "None" : string.Join(", ", rights);
                return ApiResponse.Json(result);
            case "RetrieveUserPrivileges":
                result["RolePrivileges"] = new JsonArray([.. d.Tables.Values.Where(t => !t.IsIntersect)
                    .SelectMany(t => Enum.GetValues<Rights>().Where(r => r is not (Rights.None or Rights.All)).Select(r => Principal.PrivilegeName(r, t)))
                    .Append("prvActOnBehalfOfAnotherUser").Where(user.Has).Select(p => (JsonNode)Privilege(p))]);
                return ApiResponse.Json(result);
            case "RetrieveUserPrivilegeByPrivilegeName":
                var wanted = arguments?.Split('=', 2) is ["PrivilegeName", var literal] ? ODataFilter.Text(literal) : throw DataverseError.Syntax();
                result["RolePrivileges"] = user.Has(wanted) ? new JsonArray(Privilege(wanted)) : [];
                return ApiResponse.Json(result);
            default:
                throw DataverseError.NoSegment($"Microsoft.Dynamics.CRM.{call}");
        }
    }

    // ------------------------------------------------------------------------------------------------ notes

    private void CheckFile(Dictionary<string, object?> note, long base64Length)
    {
        var settings = d.Store.Find("organization", d.OrganizationId)!;
        // The limit applies to the text form, so a file may have three quarters of it.
        if (base64Length > (settings["maxuploadfilesize"] as int? ?? 5_242_880)) throw new DataverseError(400, "0x80044a02", "Attachment file size is too big.");
        var extension = Path.GetExtension(note.GetValueOrDefault("filename") as string ?? "").TrimStart('.');
        if (extension.Length > 0 && List("blockedattachments").Contains(extension))
            throw new DataverseError(400, "0x80043e09", "The attachment is either not a valid type or is too large. It cannot be uploaded or downloaded.");
        if (note.GetValueOrDefault("mimetype") is string type && (List("blockedmimetypes").Contains(type) || List("allowedmimetypes") is { Count: > 0 } allowed && !allowed.Contains(type)))
            throw DataverseError.Syntax($"The MIME type {type} is not allowed.");

        HashSet<string> List(string column) => ((settings[column] as string) ?? "")
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private ApiResponse Note(ApiRequest request, string message)
    {
        var body = request.Json("");
        var table = d.Tables["annotation"];
        var result = Result(message);
        var token = (string?)body["FileContinuationToken"] ?? "";
        DataverseError Unexpected() => new(400, "0x80040216", "An unexpected error occurred.");
        DataverseError WrongToken() => new(400, "0x80040216", "Invalid FileContinuationToken provided");
        switch (message)
        {
            case "InitializeAnnotationBlocksUpload":
                var planned = body["Target"] as JsonObject ?? throw DataverseError.Syntax();
                token = NewToken();
                _uploads[token] = (Guid.TryParse((string?)planned["annotationid"], out var chosen) ? chosen : null, []);
                result["FileContinuationToken"] = token;
                return ApiResponse.Json(result);

            case "UploadBlock":
                var blocks = _uploads.GetValueOrDefault(token).Blocks ?? throw WrongToken();
                var block = Convert.FromBase64String((string?)body["BlockData"] ?? "");
                if (block.Length > LargestBlock) throw new DataverseError(400, "0x80040216", "The block is larger than 4 MB.");
                blocks[(string?)body["BlockId"] ?? throw Unexpected()] = block;
                CheckFile([], (blocks.Values.Sum(b => (long)b.Length) + 2) / 3 * 4);
                return new ApiResponse(204);

            case "CommitAnnotationBlocksUpload":
                var (first, parts) = _uploads.GetValueOrDefault(token);
                if (parts is null) throw WrongToken();
                var note = body["Target"]?.DeepClone() as JsonObject ?? throw DataverseError.Syntax();
                var order = (body["BlockList"] as JsonArray ?? []).Select(id => (string)id!).ToList();
                if (order.Exists(id => !parts.ContainsKey(id))) throw Unexpected();
                byte[] file = [.. order.SelectMany(id => parts[id])];
                note["documentbody"] = Convert.ToBase64String(file);
                // Observed: a new note gets the ID that the first message named. An ID that only this one names must exist, else it is replaced by a new one.
                var id = Guid.TryParse((string?)note["annotationid"], out var given) && (given == first || d.Store.Find("annotation", given) is not null)
                    ? given : Guid.CreateVersion7();
                note.Remove("annotationid");
                // An existing note is replaced.
                var row = d.Store.Find("annotation", id) is { } old ? Change(request, old, Read(table, note).Values) : Insert(request, table, note, id: id);
                // An empty text would be stored as an empty column; an empty file is still a file.
                if (file.Length == 0) row = Write(table, id, new() { ["isdocument"] = true, ["filesize"] = 0 }, request.Principal.Id, request.Principal.ApplicationId);
                _uploads.Remove(token);
                result["AnnotationId"] = row.Id.ToString("D");
                result["FileSizeInBytes"] = file.Length;
                return ApiResponse.Json(result);

            case "InitializeAnnotationBlocksDownload":
                var target = Resolve(table, (string?)body["Target"]?["annotationid"] ?? throw DataverseError.Syntax()).Require();
                request.Principal.Demand(Rights.Read, target);
                token = NewToken();
                _downloads[token] = Convert.FromBase64String(target["documentbody"] as string ?? "");
                result["FileContinuationToken"] = token;
                result["FileSizeInBytes"] = _downloads[token].Length;
                result["FileName"] = target["filename"] as string;
                return ApiResponse.Json(result);

            default:
                var content = _downloads.GetValueOrDefault(token) ?? throw WrongToken();
                var (offset, length) = ((long?)body["Offset"] ?? 0, (long?)body["BlockLength"] ?? 0);
                if (offset < 0 || offset > content.Length || length <= 0) throw Unexpected();
                result["Data"] = Convert.ToBase64String(content.AsSpan((int)offset, (int)Math.Min(Math.Min(length, LargestBlock), content.Length - offset)));
                return ApiResponse.Json(result);
        }
    }

    private static string NewToken() => new Guid(RandomNumberGenerator.GetBytes(16)).ToString("D");
}
