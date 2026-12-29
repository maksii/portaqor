using Microsoft.Extensions.DependencyInjection;
using Portaqor.Hosting;

namespace Portaqor.Threshold;

/// <summary>Registers the module Threshold.</summary>
internal static class ThresholdSetup
{
    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<AccessFacts>();
        services.AddSingleton<ContactCards>();
        services.AddSingleton<CallerReader>();
        services.AddSingleton<BaselineCompiler>();
        services.AddSingleton<RecordFilterParser>();
        services.AddSingleton<RecordFilters>();
        services.AddSingleton<QueryPlanner>();
        services.AddSingleton<EvaluatorRunner>();
        services.AddSingleton<RuleReader>();
        services.AddSingleton<RowAccessMaker>();
        services.AddSingleton<AccessColumns>();
        services.AddSingleton<WriteRules>();
        services.AddSingleton<RowDecisions>();
        services.AddSingleton<ChangeChecks>();
        services.AddSingleton<CreateChecks>();
        services.AddSingleton<Explainer>();
        services.AddSingleton<RegistrationReview>();
        services.AddSingleton<NestedLinkProbe>();
        services.AddSingleton<IAccessControl, AccessControl>();
        services.AddSingleton<IAccessCacheFactory, AccessCacheFactory>();
        services.AddSingleton<IEnvironmentCheck, PermissionCheck>();
        services.AddSingleton<IEnvironmentCheck, ActingCheck>();
        services.AddSingleton<IEndpointModule, ExplainEndpoint>();
        services.AddHostedService<FactRefresher>();
    }
}
