using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using Amiasea.Aspire.Workflow.Contract;
using Microsoft.Extensions.DependencyInjection;

namespace Amiasea.Aspire.Workflow;

public sealed class SeedWorkflowOptions : WorkflowOptions
{
    public string ProjectPath { get; set; } = "../../../dev-seeding/src/Amiasea.Reseller.Seeding/Amiasea.Reseller.Seeding.csproj";
}

public sealed class SeedWorkflow(
    [FromKeyedServices("data")] DataWorkflow dataWorkflow,
    [FromKeyedServices("appconfiguration")] AppConfigurationWorkflow appConfigurationWorkflow) : WorkflowResource<SeedWorkflowOptions>
{
    private readonly DataWorkflow _dataWorkflow = dataWorkflow;
    private readonly AppConfigurationWorkflow _appConfigurationWorkflow = appConfigurationWorkflow;
    private IResourceBuilder<DotnetProjectResource>? _seeder;

    public IResourceBuilder<DotnetProjectResource> Seeder =>
        _seeder ?? throw new InvalidOperationException("Configure() has not run yet.");

    public override void Configure()
    {
        var projectPath = Path.GetFullPath(
            Path.Combine(Builder.AppHostDirectory, Options.ProjectPath));

        // The seeder runs as a host process, not a Docker container, so it must use the
        // host-facing connection string (localhost / 127.0.0.1). The connection string on
        // _dataWorkflow.Database has 'host.docker.internal' substituted in for containers
        // and is not reachable from a host process.
        _seeder = Builder.AddDotnetProject("dev-seeding", projectPath)
            .WithEnvironment("SQL_CONNECTION_STRING", _dataWorkflow.HostConnectionString)
            .WithEnvironment("AppConfiguration__ConnectionString", _appConfigurationWorkflow.AppConfiguration.Resource.ConnectionStringExpression)
            .WithParentRelationship(this)
            .WithExplicitStart();
    }

    protected override void ConfigureResources(IServiceProvider services)
    {
      var nugetAuthToken = services.GetRequiredService<NuGetAuthToken>();

      _seeder.WithEnvironment("NUGET_AUTH_TOKEN", nugetAuthToken.Value);
    }

    protected override async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        await StartOnlyAsync(Seeder.Resource, "Failed to start dev-seeding.", cancellationToken);

        // Wait for the seeder process to exit
        var notifications = Services.GetRequiredService<ResourceNotificationService>();
        var exitEvent = await notifications.WaitForResourceAsync(
            Seeder.Resource.Name,
            e => KnownResourceStates.TerminalStates.Contains(e.Snapshot.State?.Text),
            cancellationToken);

        var finalState = exitEvent.Snapshot.State?.Text;
        var exitCode = exitEvent.Snapshot.ExitCode;

        if (finalState != KnownResourceStates.Finished &&
            !(finalState == KnownResourceStates.Exited && exitCode is null or 0))
        {
            throw new InvalidOperationException(
                $"Dev seeding failed (state: '{finalState}', exit code: {exitCode}).");
        }
    }

    protected override async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        if (_seeder is not null)
        {
            await StopAndWaitBestEffortAsync(cancellationToken);
        }
    }

    private async Task StartOnlyAsync(IResource resource, string failureMessage, CancellationToken cancellationToken)
    {
        var commands = Services.GetRequiredService<ResourceCommandService>();

        var result = await commands.ExecuteCommandAsync(
            resource,
            KnownResourceCommands.StartCommand,
            cancellationToken: cancellationToken);

        if (!result.Success)
        {
            throw new InvalidOperationException(result.Message ?? failureMessage);
        }

        var notifications = Services.GetRequiredService<ResourceNotificationService>();
        await notifications.WaitForResourceAsync(
            resource.Name,
            KnownResourceStates.Running,
            cancellationToken);
    }

    private async Task StopAndWaitBestEffortAsync(CancellationToken cancellationToken)
    {
        var commands = Services.GetRequiredService<ResourceCommandService>();
        var notifications = Services.GetRequiredService<ResourceNotificationService>();

        try
        {
            await commands.ExecuteCommandAsync(
                _seeder!.Resource,
                KnownResourceCommands.StopCommand,
                cancellationToken: cancellationToken);

            await notifications.WaitForResourceAsync(
                _seeder.Resource.Name,
                e => e.Snapshot.State?.Text is null ||
                     e.Snapshot.State.Text == KnownResourceStates.NotStarted ||
                     KnownResourceStates.TerminalStates.Contains(e.Snapshot.State.Text),
                cancellationToken);
        }
        catch
        {
        }
    }
}
