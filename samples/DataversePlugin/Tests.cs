using System.Net;
using System.Net.Http;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace Sample.DataversePlugin;

// Compile with -p:PluginTests=true. Only the organization service and HTTP transport are simulated.
internal sealed class Tests : IServiceProvider, IOrganizationServiceFactory, IOrganizationService, IManagedIdentityService
{
    private static readonly string Key = Guid.NewGuid().ToString("N");
    private static readonly Guid Api = Guid.NewGuid();
    private static readonly Guid Organization = Guid.NewGuid();
    private readonly Guid _order = Guid.NewGuid();
    private readonly Guid _request = Guid.NewGuid();
    private readonly RemoteExecutionContext _context = new()
    {
        OrganizationId = Organization,
        InitiatingUserId = Guid.NewGuid(),
        Stage = 40,
        IsInTransaction = true,
        MessageName = "smp_SubmitReview",
    };
    private readonly OrderReview _plugin;
    private readonly List<string> _posts = new();
    private readonly bool _managed;
    private bool _identityFails;
    private string? _scope;
    private bool _canRead = true;
    private int _reads;
    private int _status = 202;
    private string? _response = """{"reference":"ABCD-1234"}""";

    private Tests(bool create = false, bool managed = false)
    {
        _managed = managed;
        var credential = managed ? $"managed {Api:D}" : Key;
        _plugin = new OrderReview(Organization.ToString(), $"backend.example.com {credential}", () => new Hook(this));
        _context.UserId = _context.InitiatingUserId;
        if (create)
        {
            _context.MessageName = "Create";
            _context.Mode = 1;
            _context.PrimaryEntityName = "smp_order";
            _context.PrimaryEntityId = _order;
            _context.OperationId = _request;
            _context.IsInTransaction = false;
        }
        else
        {
            _context.InputParameters["OrderId"] = _order;
            _context.InputParameters["RequestId"] = _request;
            _context.InputParameters["InitiatingUserId"] = Guid.NewGuid();
            _context.InputParameters["OrganizationId"] = Guid.NewGuid();
            _context.InputParameters["Url"] = "https://ignored.example.com";
        }
    }

    private static void Main()
    {
        var action = new Tests();
        action.Execute();
        Check(action._reads == 1 && action._posts.Count == 1, "The action must read once and submit once.");
        Check((string)action._context.OutputParameters["Reference"] == "ABCD-1234", "Missing receipt.");

        var managed = new Tests(managed: true);
        managed.Execute();
        Check(managed._scope == $"api://{Api:D}/.default" && managed._posts.Count == 1, "Wrong application token scope.");
        managed._identityFails = true;
        Refused(managed.Execute);
        Check(managed._posts.Count == 1, "A failed token request must stop delivery.");

        var create = new Tests(create: true) { _status = 503 };
        Refused(create.Execute, retry: true);
        create._status = 202;
        create.Execute();
        Check(create._reads == 2 && create._posts.Count == 2 && create._posts[0] == create._posts[1], "Retry changed payload or skipped authorization.");
        Check(create._context.OutputParameters.Count == 0, "Create must preserve its outputs.");

        foreach (var status in new[] { 408, 429, 500, 503, 504, -1, -2 })
        {
            Refused(new Tests(true) { _status = status }.Execute, retry: true);
            Refused(new Tests { _status = status }.Execute);
        }
        foreach (var status in new[] { 200, 302, 400, 401, 403 })
            Refused(new Tests(true) { _status = status, _response = Key }.Execute);
        foreach (var body in new[] { null, "{}", "bad json", $"{{\"reference\":\"{Key}\"}}" })
            Refused(new Tests(true) { _response = body }.Execute, retry: true);

        foreach (var host in new[] { "127.0.0.1", "localhost", "https://backend.example.com", "host.example.com?q", "a.example.com/path", "other@example.com" })
            Refused(() => _ = new OrderReview(Organization.ToString(), $"{host} {Key}"));
        Refused(() => _ = new OrderReview(Organization.ToString(), "backend.example.com short"));
        Refused(() => _ = new OrderReview(Organization.ToString(), "backend.example.com managed https://other.example.com"));
        Refused(() => _ = new OrderReview(Organization.ToString(), $"backend.example.com managed {Guid.Empty:D}"));
        Refused(() => _ = new OrderReview(Organization.ToString(), $"backend.example.com {Key}\r\nInjected:bad"));
        Refused(() => _ = new OrderReview(Guid.Empty.ToString(), $"backend.example.com {Key}"));

        NoPost(t => t._canRead = false);
        NoPost(t => t._context.OrganizationId = Guid.NewGuid());
        NoPost(t => t._context.InitiatingUserId = Guid.Empty);
        NoPost(t => t._context.UserId = Guid.NewGuid());
        NoPost(t => t._context.InputParameters.Remove("OrderId"));
        NoPost(t => t._context.InputParameters["RequestId"] = Guid.Empty);
        NoPost(t => t._context.InputParameters["OrderId"] = t._order.ToString());
        NoPost(t => t._context.Stage = 20);
        NoPost(t => t._context.Mode = 1);
        NoPost(t => t._context.MessageName = "smp_ReviewOrder");
        NoPost(t => t._context.IsInTransaction = true, create: true);
        NoPost(t => t._context.OperationId = Guid.Empty, create: true);
        NoPost(t => t._context.PrimaryEntityName = "contact", create: true);
        NoPost(t => t._context.Mode = 0, create: true);
        Console.WriteLine("Passed Dataverse plug-in submission, identity, authorization, registration and delivery checks.");
    }

    private void Execute() => _plugin.Execute(this);

    private static void NoPost(Action<Tests> change, bool create = false)
    {
        var test = new Tests(create);
        change(test);
        Refused(test.Execute);
        Check(test._posts.Count == 0, "Unexpected HTTP request.");
    }

    private static void Refused(Action run, bool retry = false)
    {
        try { run(); }
        catch (InvalidPluginExecutionException exception)
        {
            Check(!exception.ToString().Contains(Key), "Disclosed key or remote error.");
            Check((exception.Status == OperationStatus.Retry) == retry, "Wrong retry policy.");
            return;
        }
        throw new InvalidOperationException("Expected a plug-in exception.");
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    private sealed class Hook(Tests test) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Check(test._reads == test._posts.Count + 1, "Authorization must precede delivery.");
            Check(request.Method == HttpMethod.Post && request.RequestUri.AbsoluteUri == "https://backend.example.com/v1/hooks/workforce/order.review", "Unexpected route.");
            Check(request.Headers.ConnectionClose == true, "Expected a closed connection.");
            if (test._managed)
                Check(!request.Headers.Contains("x-api-key") && request.Headers.Authorization?.ToString() == $"Bearer {Key}", "Expected only an application token.");
            else
                Check(request.Headers.Authorization == null && request.Headers.GetValues("x-api-key").Single() == Key, "Expected only the API key.");
            Check(request.Content.Headers.ContentType.MediaType == "application/json", "Unexpected media type.");
            var json = await request.Content.ReadAsStringAsync().ConfigureAwait(false);
            Check(json == $$"""{"InitiatingUserId":"{{test._context.InitiatingUserId:D}}","OrderId":"{{test._order:D}}","OrganizationId":"{{Organization:D}}","RequestId":"{{test._request:D}}"}""", "Unexpected event JSON.");
            test._posts.Add(json);
            if (test._status == -1) throw new HttpRequestException(Key);
            if (test._status == -2) throw new OperationCanceledException(Key, cancellationToken);
            return new HttpResponseMessage((HttpStatusCode)test._status) { Content = test._response is null ? null : new StringContent(test._response) };
        }
    }

    public object GetService(Type serviceType) =>
        serviceType == typeof(IPluginExecutionContext) ? _context :
        serviceType == typeof(IManagedIdentityService) && _managed ? this :
        serviceType == typeof(IOrganizationServiceFactory) ? this : throw new NotSupportedException();

    public string AcquireToken(IEnumerable<string> scopes)
    {
        _scope = scopes.Single();
        return _identityFails ? throw new InvalidOperationException(Key) : Key;
    }

    public string AcquireToken(Guid managedIdentityId, IEnumerable<string> scopes) => throw new NotSupportedException();

    public IOrganizationService CreateOrganizationService(Guid? userId)
    {
        Check(userId == _context.InitiatingUserId && userId != Guid.Empty, "Wrong caller.");
        return this;
    }

    public Entity Retrieve(string entityName, Guid id, ColumnSet columnSet)
    {
        Check(entityName == "smp_order" && id == _order && !columnSet.AllColumns && columnSet.Columns.Count == 0, "Unexpected row read.");
        _reads++;
        if (!_canRead) throw new FaultException<OrganizationServiceFault>(new OrganizationServiceFault(), Key);
        return new Entity(entityName, id);
    }

    public Guid Create(Entity entity) => throw new NotSupportedException();
    public void Update(Entity entity) => throw new NotSupportedException();
    public void Delete(string entityName, Guid id) => throw new NotSupportedException();
    public OrganizationResponse Execute(OrganizationRequest request) => throw new NotSupportedException();
    public EntityCollection RetrieveMultiple(QueryBase query) => throw new NotSupportedException();
    public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
    public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
}
