using System.IO;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Azure.Data.AppConfiguration;
using Amiasea.Aspire.Workflow.Contract;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Amiasea.Aspire.Workflow;

public sealed class AppConfigurationWorkflowOptions : WorkflowOptions
{
    public string ResourceName { get; set; } = "appconfig";
}

public sealed class AppConfigurationWorkflow : WorkflowResource<AppConfigurationWorkflowOptions>
{
    private IResourceBuilder<AzureAppConfigurationResource>? _appConfiguration;

    public IResourceBuilder<AzureAppConfigurationResource> AppConfiguration =>
        _appConfiguration ?? throw new InvalidOperationException("Configure() has not run yet.");

    public AppConfigurationWorkflow() : base() { }

    public override void Configure()
    {
        _appConfiguration = Builder.AddAzureAppConfiguration(Options.ResourceName)
            .RunAsEmulator(emulator => emulator
                .WithEnvironment("Tenant__HmacSha256Enabled", "true")
                .WithEnvironment("Tenant__AccessKeys__0__Id", "anonymous")
                .WithEnvironment("Tenant__AccessKeys__0__Secret", "abcdefghijklmnopqrstuvwxyz1234567890"))
            .WithParentRelationship(this)
            .WithExplicitStart();
    }

    protected override async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        await StartOnlyAsync(AppConfiguration.Resource, "Failed to start App Configuration.", cancellationToken);
        await SeedAppConfigurationAsync(cancellationToken);
    }

    protected override async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        if (_appConfiguration is not null)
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
                _appConfiguration!.Resource,
                KnownResourceCommands.StopCommand,
                cancellationToken: cancellationToken);

            await notifications.WaitForResourceAsync(
                _appConfiguration.Resource.Name,
                e => e.Snapshot.State?.Text is null ||
                     e.Snapshot.State.Text == KnownResourceStates.NotStarted ||
                     KnownResourceStates.TerminalStates.Contains(e.Snapshot.State.Text),
                cancellationToken);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Seeds the AppHost's "Agents", "Quartz", and "Seeding" configuration sections into
    /// App Configuration. Leaf keys are written using their full configuration path
    /// (e.g. Agents:{Capability}:{Kind}:{Setting} or Quartz:Jobs:{Job}:{Setting}), so
    /// nested jobs, triggers, and arrays survive the round trip.
    /// </summary>
    private async Task SeedAppConfigurationAsync(CancellationToken cancellationToken)
    {
        var connectionString = await AppConfiguration.Resource.ConnectionStringExpression
            .GetValueAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return;
        }

        var client = new ConfigurationClient(connectionString);

        foreach (var sectionName in new[] { "Agents", "Quartz", "Seeding" })
        {
            await SeedSectionAsync(client, Builder.Configuration.GetSection(sectionName), cancellationToken);
        }
    }

    private static async Task SeedSectionAsync(
        ConfigurationClient client,
        IConfigurationSection section,
        CancellationToken cancellationToken)
    {
        foreach (var child in section.GetChildren())
        {
            if (child.GetChildren().Any())
            {
                await SeedSectionAsync(client, child, cancellationToken);
            }
            else
            {
                await client.SetConfigurationSettingAsync(
                    child.Path,
                    child.Value ?? string.Empty,
                    null,
                    cancellationToken);
            }
        }
    }
}
