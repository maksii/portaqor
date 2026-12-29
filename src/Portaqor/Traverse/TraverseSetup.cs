using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Portaqor.Hosting;

namespace Portaqor.Traverse;

/// <summary>Registers the module Traverse.</summary>
internal static class TraverseSetup
{
    public static void Add(IServiceCollection services)
    {
        services.TryAddSingleton<EngineTimes>();
        services.AddSingleton<JobStarter>();
        services.AddSingleton<SingleJobs>();
        services.AddSingleton<ExclusiveLocks>();
        services.AddSingleton<IJobStarter>(provider => provider.GetRequiredService<JobStarter>());
        services.AddSingleton<EndedJobLog>();
        services.AddSingleton<IJobsFactory, JobsFactory>();
        services.AddSingleton<JobAccess>();
        services.AddSingleton<IJobAccess>(provider => provider.GetRequiredService<JobAccess>());
        services.AddSingleton<JobResubmission>();
        services.AddSingleton<JobControl>();
        services.AddSingleton<IJobControl>(provider => provider.GetRequiredService<JobControl>());
        services.AddSingleton<IWorkSource, ConsumerJobs>();
        services.AddSingleton<IWorkSource, EndedWork>();
        services.AddSingleton<WorkCatalog>();
        services.AddSingleton<AttemptAccess>();
        services.AddSingleton<EngineServices>();
        services.AddSingleton<Storage.IRetentionTask, JobDataSweep>();
        services.AddSingleton<ShownJobs>();
        services.AddSingleton<Storage.IRetentionTask>(provider => provider.GetRequiredService<ShownJobs>());
        services.AddHostedService<JobEngine>();
        services.AddHostedService<ScheduleRunner>();
        services.AddSingleton<IEndpointModule, JobEndpoints>();
        services.AddSingleton<IPortaqorCommand, WorkCommand>();
    }
}
