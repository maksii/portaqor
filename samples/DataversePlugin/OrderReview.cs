using System.Net.Http;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace Sample.DataversePlugin;

/// <summary>Request a review from a global action or after Dataverse creates an order.</summary>
public sealed class OrderReview : IPlugin
{
    private readonly PortaqorEvent<ReviewRequested> _reviews;

    public OrderReview(string unsecure, string secure) : this(unsecure, secure, null) { }

    internal OrderReview(string unsecure, string secure, Func<HttpMessageHandler>? transport) =>
        _reviews = new PortaqorEvent<ReviewRequested>(unsecure, secure, "workforce", "order.review", transport);

    public void Execute(IServiceProvider serviceProvider)
    {
        if (serviceProvider.GetService(typeof(IPluginExecutionContext)) is not IPluginExecutionContext context ||
            serviceProvider.GetService(typeof(IOrganizationServiceFactory)) is not IOrganizationServiceFactory factory ||
            context.Stage != 40 || context.InitiatingUserId == Guid.Empty || context.UserId != context.InitiatingUserId)
            throw new InvalidPluginExecutionException("Register PostOperation in the calling user's context.");

        Guid order;
        Guid request;
        switch (context)
        {
            case { MessageName: "smp_SubmitReview", Mode: 0 }:
                order = Parameter(context, "OrderId");
                request = Parameter(context, "RequestId");
                break;
            case { MessageName: "Create", PrimaryEntityName: "smp_order", Mode: 1, IsInTransaction: false }:
                order = context.PrimaryEntityId;
                request = context.OperationId;
                break;
            default:
                throw new InvalidPluginExecutionException("Check the review message, entity and execution mode.");
        }
        if (order == Guid.Empty || request == Guid.Empty)
            throw new InvalidPluginExecutionException("An order review requires a nonempty OrderId and RequestId.");

        // Check row access under the initiating user even when the background step runs later.
        try
        {
            var service = factory.CreateOrganizationService(context.InitiatingUserId);
            service.Retrieve("smp_order", order, new ColumnSet());
        }
        catch (FaultException<OrganizationServiceFault>)
        {
            throw new InvalidPluginExecutionException("Could not read the order as the calling user.");
        }

        var reference = _reviews.Send(serviceProvider, context, new ReviewRequested
        {
            OrderId = order,
            RequestId = request,
            OrganizationId = context.OrganizationId,
            InitiatingUserId = context.InitiatingUserId,
        });
        if (context.Mode == 0) context.OutputParameters["Reference"] = reference;
    }

    private static Guid Parameter(IPluginExecutionContext context, string name) =>
        context.InputParameters.TryGetValue(name, out var value) && value is Guid id ? id : Guid.Empty;
}

public sealed class ReviewRequested
{
    public Guid OrderId { get; set; }
    public Guid RequestId { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid InitiatingUserId { get; set; }
}
