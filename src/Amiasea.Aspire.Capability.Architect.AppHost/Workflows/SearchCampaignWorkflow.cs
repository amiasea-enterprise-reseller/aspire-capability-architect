using System.Globalization;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Amiasea.Aspire.Workflow.Contract;
using Microsoft.Extensions.DependencyInjection;

namespace Amiasea.Aspire.Workflow;

public sealed class SearchCampaignWorkflowOptions : WorkflowOptions
{
    public string ImageTag { get; set; } = "latest";
    public string MessagingResourceName { get; set; } = "messaging";
    public string HubResourceName { get; set; } = "hub";
    public string DatabaseResourceName { get; set; } = "search-campaign-db";
    public string SqlServerResourceName { get; set; } = "sql";
    public bool StartMessagingAndHub { get; set; } = true;

    public decimal ValuationThreshold { get; set; } = 0.5m;

    public string LiteLlmResourceName { get; set; } = "litellm";
    public string LiteLlmContextRelativePath { get; set; } = "../../lite-llm";
    public string LiteLlmDockerfileName { get; set; } = "Dockerfile.litellm";
    public string LiteLlmConfigFileName { get; set; } = "config.test.yaml";
    public string LiteLlmMasterKey { get; set; } = "";
    public bool StartLiteLlm { get; set; } = true;

    public string MockLlmResourceName { get; set; } = "mock-llm";
    public string MockLlmContextRelativePath { get; set; } = "../../lite-llm";
    public string MockLlmDockerfileName { get; set;} = "Dockerfile.test";
    public int MockLlmPort { get; set; } = 8090;
    public string MockLlmModelName { get; set; } = "fake";
    public string MockLlmApiKey { get; set; } = "fake-key";
    public bool StartMockLlm { get; set; } = true;
}

public sealed class SearchCampaignWorkflow(
    [FromKeyedServices("data")] DataWorkflow dataWorkflow) : WorkflowResource<SearchCampaignWorkflowOptions>
{
    private readonly DataWorkflow _dataWorkflow = dataWorkflow;
    private IResourceBuilder<AzureServiceBusResource>? _messaging;
    private IResourceBuilder<ContainerResource>? _mockLlm;
    private IResourceBuilder<ContainerResource>? _litellm;
    private IResourceBuilder<AzureAppConfigurationResource>? _appConfiguration;
    private IResourceBuilder<ContainerResource>? _hub;

    public IResourceBuilder<AzureSqlDatabaseResource> Database => _dataWorkflow.Database;

    public IResourceBuilder<AzureServiceBusResource> Messaging =>
        _messaging ?? throw new InvalidOperationException("Configure() has not run yet.");

    public IResourceBuilder<ContainerResource> Hub =>
        _hub ?? throw new InvalidOperationException("Configure() has not run yet.");

    public IResourceBuilder<ContainerResource> LiteLlm =>
        _litellm ?? throw new InvalidOperationException("Configure() has not run yet.");

    public IResourceBuilder<ContainerResource> MockLlm =>
        _mockLlm ?? throw new InvalidOperationException("Configure() has not run yet.");

    protected override void RegisterCommands()
    {
        RegisterStartCommand(
            displayName: "Start Search Campaign Infrastructure",
            customHandler: async context =>
            {
                await StartAsync(context.CancellationToken);

                string? mockLlmBaseUrl = null;
                string? litellmBaseUrl = null;
                if (Options.StartMessagingAndHub && Options.StartLiteLlm)
                {
                    if (Options.StartMockLlm)
                    {
                        mockLlmBaseUrl = await MockLlm.GetEndpoint("http")
                            .GetValueAsync(context.CancellationToken);
                    }

                    litellmBaseUrl = await LiteLlm.GetEndpoint("http")
                        .GetValueAsync(context.CancellationToken);
                }

                return CommandResults.Success(
                    message: "Search campaign infrastructure is ready.",
                    result: JsonSerializer.Serialize(new
                    {
                        ConnectionString = await GetConnectionStringAsync(context.CancellationToken),
                        ValuationThreshold = Options.ValuationThreshold,
                        MessagingConnectionString = Options.StartMessagingAndHub
                            ? await GetMessagingConnectionStringAsync(context.CancellationToken)
                            : null,
                        LiteLlmBaseUrl = litellmBaseUrl,
                        MockLlmBaseUrl = mockLlmBaseUrl,
                        Messaging = Messaging.Resource.Name,
                        Hub = Hub.Resource.Name,
                        LiteLlm = Options.StartMessagingAndHub && Options.StartLiteLlm
                            ? LiteLlm.Resource.Name
                            : null,
                        MockLlm = Options.StartMessagingAndHub && Options.StartLiteLlm && Options.StartMockLlm
                            ? MockLlm.Resource.Name
                            : null,
                        Queues = new[]
                        {
                            "candidate-listings",
                            "listing-qualification",
                            "listing-itemization",
                            "listing-valuation",
                            "sourcing"
                        }
                    }),
                    resultFormat: CommandResultFormat.Json);
            });

        RegisterStopCommand(displayName: "Stop Search Campaign Infrastructure");
    }

    public override void Configure()
    {
        _messaging = Builder.AddAzureServiceBus(Options.MessagingResourceName)
            .RunAsEmulator();

        _messaging.AddServiceBusQueue("sourcing")
            .WithProperties(queue =>
            {
                queue.MaxDeliveryCount = 10;
                queue.LockDuration = TimeSpan.FromMinutes(1);
            });

        _messaging.AddServiceBusQueue("candidate-listings")
            .WithProperties(queue =>
            {
                queue.MaxDeliveryCount = 10;
                queue.LockDuration = TimeSpan.FromMinutes(2);
            });

        _messaging.AddServiceBusQueue("listing-qualification")
            .WithProperties(queue =>
            {
                queue.MaxDeliveryCount = 8;
                queue.LockDuration = TimeSpan.FromMinutes(3);
            });

        _messaging.AddServiceBusQueue("listing-itemization")
            .WithProperties(queue =>
            {
                queue.MaxDeliveryCount = 8;
                queue.LockDuration = TimeSpan.FromMinutes(5);
            });

        _messaging.AddServiceBusQueue("listing-valuation")
            .WithProperties(queue =>
            {
                queue.MaxDeliveryCount = 8;
                queue.LockDuration = TimeSpan.FromMinutes(3);
            });

        _messaging
            .WithParentRelationship(this)
            .WithExplicitStart();

        _appConfiguration = Builder.AddAzureAppConfiguration("appconfiguration")
            .RunAsEmulator();

        if (Options.StartLiteLlm)
        {
            if (Options.StartMockLlm)
            {
                var mockContextPath = Path.GetFullPath(
                    Path.Combine(Builder.AppHostDirectory, Options.MockLlmContextRelativePath));

                _mockLlm = Builder
                    .AddContainer(Options.MockLlmResourceName, "ghcr.io/potterluo/gpt-zero:latest")
                    .WithBindMount(mockContextPath, "/mock")
                    .WithEntrypoint("python")
                    .WithArgs("-u", "/mock/gptzero_mock.py")
                    .WithResourceTypeDisplayName("Mock LLM (gpt-zero)")
                    .WithEnvironment("GPTZERO_HOST", "0.0.0.0")
                    .WithEnvironment("GPTZERO_PORT", Options.MockLlmPort.ToString())
                    .WithEnvironment("GPTZERO_MODEL", Options.MockLlmModelName)
                    .WithEnvironment("GPTZERO_REQUIRE_API_KEY", Options.MockLlmApiKey)
                    .WithEnvironment("GPTZERO_TTFT_MS", "0")
                    .WithEnvironment("GPTZERO_TPOT_MS", "0")
                    .WithEnvironment("GPTZERO_JITTER", "0")
                    .WithEnvironment("GPTZERO_TOKENIZER", "heuristic")
                    .WithEnvironment("GPTZERO_MOCK_RESPONSES", "/mock/mock-responses.json")
                    .WithEnvironment("GPTZERO_LOG_FILE", "/tmp/gptzero-requests.jsonl")
                    .WithHttpEndpoint(targetPort: Options.MockLlmPort, name: "http")
                    .WithHttpHealthCheck("/health")
                    .WithLifetime(ContainerLifetime.Session)
                    .WithParentRelationship(this)
                    .WithExplicitStart()
                    .WithOtlpExporter();
            }

            var litellmContextPath = Path.GetFullPath(
                Path.Combine(Builder.AppHostDirectory, Options.LiteLlmContextRelativePath));

            _litellm = Builder
                .AddContainer(Options.LiteLlmResourceName, "ghcr.io/berriai/litellm:main-stable")
                .WithBindMount(litellmContextPath, "/config", isReadOnly: true)
                .WithResourceTypeDisplayName("LiteLLM Proxy")
                .WithEnvironment("LITELLM_MASTER_KEY", Options.LiteLlmMasterKey)
                .WithHttpEndpoint(targetPort: 4000, name: "http")
                .WithHttpHealthCheck("/health/liveliness")
                .WithArgs("--config", $"/config/{Options.LiteLlmConfigFileName}", "--port", "4000")
                .WithLifetime(ContainerLifetime.Session)
                .WithParentRelationship(this)
                .WithExplicitStart();

            if (Options.StartMockLlm)
            {
                _litellm
                    .WithEnvironment(
                        "MOCK_LLM_API_BASE",
                        ReferenceExpression.Create($"{MockLlm.GetEndpoint("http")}/v1"))
                    .WithEnvironment("MOCK_LLM_API_KEY", Options.MockLlmApiKey)
                    .WaitFor(MockLlm);
            }
        }

        _hub = Builder
            .AddContainer($"{Options.HubResourceName}", "amiasea/netcore-host-worker-hub", Options.ImageTag)
            .WithImageRegistry("ghcr.io")
            .WithImagePullPolicy(ImagePullPolicy.Always)
            .WithResourceTypeDisplayName("Hub Workers")
            .WithReference(_messaging)
            .WithReference(_appConfiguration!)
            .WithReference(Database)
            .WithLifetime(ContainerLifetime.Session)
            .WithParentRelationship(this)
            .WithExplicitStart();

        if (Options.StartLiteLlm)
        {
            _hub
                .WithEnvironment("LiteLLM__BaseUrl", LiteLlm.GetEndpoint("http"))
                .WithEnvironment("AppConfiguration__Endpoint", _appConfiguration!.GetEndpoint("http"))
                .WaitFor(LiteLlm);
        }
    }

    protected override void ConfigureResources(IServiceProvider services)
    {
        var catalog = services.GetRequiredService<CapabilityCatalog>();
        var nugetConfig = services.GetRequiredService<NuGetConfigPath>();

        _hub = _hub!
            .WithNuGetConfig(nugetConfig.Value)
            .WithEnvironment("CapabilityProjects", catalog.WorkerReferenceList)
            .WithEnvironment("Configuration", "Debug")
            .WithEnvironment("DOTNET_ENVIRONMENT", "Development")
            .WithEnvironment("SearchCampaign__ValuationThreshold", Options.ValuationThreshold.ToString("0.########", CultureInfo.InvariantCulture))
            .WithBindMount(catalog.CapabilitiesHostRoot, "/external", isReadOnly: true);
    }

    private async Task<string> GetConnectionStringAsync(CancellationToken cancellationToken)
    {
        var connectionString = await _dataWorkflow.GetConnectionStringAsync(cancellationToken);

        return string.IsNullOrWhiteSpace(connectionString)
            ? throw new InvalidOperationException("The search campaign database connection string is unavailable.")
            : connectionString;
    }

    private async Task<string> GetMessagingConnectionStringAsync(CancellationToken cancellationToken)
    {
        var connectionString = await Messaging.Resource.ConnectionStringExpression
            .GetValueAsync(cancellationToken);

        return string.IsNullOrWhiteSpace(connectionString)
            ? throw new InvalidOperationException("The Service Bus connection string is unavailable.")
            : connectionString;
    }

    protected override async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        var commands = Services.GetRequiredService<ResourceCommandService>();
        var notifications = Services.GetRequiredService<ResourceNotificationService>();

        if (!Options.StartMessagingAndHub)
        {
            return;
        }

        var messagingStart = commands.ExecuteCommandAsync(
            Messaging.Resource,
            KnownResourceCommands.StartCommand,
            cancellationToken: cancellationToken);

        var mockStart = (Options.StartLiteLlm && Options.StartMockLlm)
            ? commands.ExecuteCommandAsync(
                MockLlm.Resource,
                KnownResourceCommands.StartCommand,
                cancellationToken: cancellationToken)
            : null;

        await Task.WhenAll(mockStart is null
            ? new[] { messagingStart }
            : new[] { messagingStart, mockStart });

        var messagingResult = await messagingStart;
        if (!messagingResult.Success)
        {
            throw new InvalidOperationException(
                messagingResult.Message ?? "Failed to start Service Bus messaging.");
        }

        await notifications.WaitForResourceAsync(
            Messaging.Resource.Name,
            KnownResourceStates.Running,
            cancellationToken);

        await notifications.WaitForResourceHealthyAsync(
            Messaging.Resource.Name,
            WaitBehavior.WaitOnResourceUnavailable,
            cancellationToken);

        if (Options.StartLiteLlm && Options.StartMockLlm)
        {
            var mockResult = await mockStart!;
            if (!mockResult.Success)
            {
                throw new InvalidOperationException(
                    mockResult.Message ?? "Failed to start mock LLM (gpt-zero).");
            }

            await notifications.WaitForResourceAsync(
                MockLlm.Resource.Name,
                KnownResourceStates.Running,
                cancellationToken);

            await notifications.WaitForResourceHealthyAsync(
                MockLlm.Resource.Name,
                WaitBehavior.WaitOnResourceUnavailable,
                cancellationToken);
        }

        if (Options.StartLiteLlm)
        {
            var litellmResult = await commands.ExecuteCommandAsync(
                LiteLlm.Resource,
                KnownResourceCommands.StartCommand,
                cancellationToken: cancellationToken);

            if (!litellmResult.Success)
            {
                throw new InvalidOperationException(
                    litellmResult.Message ?? "Failed to start LiteLLM proxy.");
            }

            await notifications.WaitForResourceAsync(
                LiteLlm.Resource.Name,
                KnownResourceStates.Running,
                cancellationToken);

            await notifications.WaitForResourceHealthyAsync(
                LiteLlm.Resource.Name,
                WaitBehavior.WaitOnResourceUnavailable,
                cancellationToken);
        }

        var hubResult = await commands.ExecuteCommandAsync(
            Hub.Resource,
            KnownResourceCommands.StartCommand,
            cancellationToken: cancellationToken);

        if (!hubResult.Success)
        {
            throw new InvalidOperationException(
                hubResult.Message ?? "Failed to start Hub workers.");
        }

        await notifications.WaitForResourceAsync(
            Hub.Resource.Name,
            KnownResourceStates.Running,
            cancellationToken);

        await notifications.WaitForResourceHealthyAsync(
            Hub.Resource.Name,
            WaitBehavior.WaitOnResourceUnavailable,
            cancellationToken);
    }

    protected override async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        var commands = Services.GetRequiredService<ResourceCommandService>();
        var notifications = Services.GetRequiredService<ResourceNotificationService>();

        if (Options.StartMessagingAndHub)
        {
            await StopAndWaitBestEffortAsync(commands, notifications, Hub.Resource, cancellationToken);

            if (Options.StartLiteLlm)
            {
                await StopAndWaitBestEffortAsync(commands, notifications, LiteLlm.Resource, cancellationToken);

                if (Options.StartMockLlm)
                {
                    await StopAndWaitBestEffortAsync(commands, notifications, MockLlm.Resource, cancellationToken);
                }
            }

            var messagingResult = await commands.ExecuteCommandAsync(
                Messaging.Resource,
                KnownResourceCommands.StopCommand,
                cancellationToken: cancellationToken);

            if (messagingResult.Success)
            {
                await notifications.WaitForResourceAsync(
                    Messaging.Resource.Name,
                    e => e.Snapshot.State?.Text is null ||
                         e.Snapshot.State.Text == KnownResourceStates.NotStarted ||
                         KnownResourceStates.TerminalStates.Contains(e.Snapshot.State.Text),
                    cancellationToken);
            }
        }
    }

    private static async Task StopAndWaitBestEffortAsync(
        ResourceCommandService commands,
        ResourceNotificationService notifications,
        IResource resource,
        CancellationToken cancellationToken)
    {
        try
        {
            await commands.ExecuteCommandAsync(
                resource,
                KnownResourceCommands.StopCommand,
                cancellationToken: cancellationToken);

            await notifications.WaitForResourceAsync(
                resource.Name,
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
