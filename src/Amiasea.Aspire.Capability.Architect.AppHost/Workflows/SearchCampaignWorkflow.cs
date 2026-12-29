using System.Globalization;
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

public sealed class SearchCampaignWorkflowOptions : WorkflowOptions
{
    public string ImageTag { get; set; } = "latest";
    public string MessagingResourceName { get; set; } = "messaging";
    public string HubResourceName { get; set; } = "hub";
    public string DatabaseResourceName { get; set; } = "search-campaign-db";
    public string SqlServerResourceName { get; set; } = "sql";
    public bool StartMessagingAndHub { get; set; } = true;

    public List<ServiceBusQueueOptions> Queues { get; set; } = new()
    {
        new() { Name = "sourcing", MaxDeliveryCount = 10, LockDuration = TimeSpan.FromMinutes(1) },
        new() { Name = "candidate-listings", MaxDeliveryCount = 10, LockDuration = TimeSpan.FromMinutes(2) },
        new() { Name = "listing-qualification", MaxDeliveryCount = 8, LockDuration = TimeSpan.FromMinutes(3) },
        new() { Name = "listing-itemization", MaxDeliveryCount = 8, LockDuration = TimeSpan.FromMinutes(5) },
        new() { Name = "listing-valuation", MaxDeliveryCount = 8, LockDuration = TimeSpan.FromMinutes(3) },
    };

    public decimal ValuationThreshold { get; set; } = 0.5m;

    public string LiteLlmResourceName { get; set; } = "litellm";
    public string LiteLlmContextRelativePath { get; set; } = "../../lite-llm";
    public string LiteLlmConfigFileName { get; set; } = "config.test.yaml";
    public string LiteLlmMasterKey { get; set; } = "";
    public bool StartLiteLlm { get; set; } = true;

    public string MockLlmResourceName { get; set; } = "mock-llm";
    public string MockLlmContextRelativePath { get; set; } = "../../lite-llm";
    public int MockLlmPort { get; set; } = 8090;
    public string MockLlmModelName { get; set; } = "fake";
    public string MockLlmApiKey { get; set; } = "fake-key";
    public bool StartMockLlm { get; set; } = true;

    public string ApiResourceName { get; set; } = "api";
    public string ApiImageName { get; set; } = "amiasea/aspnetcore-host-api";
    public bool StartApi { get; set; } = true;

    public string UiResourceName { get; set; } = "ui";
    public string UiImageName { get; set; } = "amiasea/blazor-host-ui";
    public bool StartUi { get; set; } = true;

    // Off, Basic, or Detailed. Applied to the API and hub containers as
    // Telemetry__Level; the capabilities read it in AddResellerTelemetry.
    public string TelemetryLevel { get; set; } = "Basic";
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
    private IResourceBuilder<ContainerResource>? _api;
    private IResourceBuilder<ContainerResource>? _ui;

    public IResourceBuilder<AzureSqlDatabaseResource> Database => _dataWorkflow.Database;

    public IResourceBuilder<AzureServiceBusResource> Messaging =>
        _messaging ?? throw new InvalidOperationException("Configure() has not run yet.");

    public IResourceBuilder<ContainerResource> Hub =>
        _hub ?? throw new InvalidOperationException("Configure() has not run yet.");

    public IResourceBuilder<ContainerResource> LiteLlm =>
        _litellm ?? throw new InvalidOperationException("Configure() has not run yet.");

    public IResourceBuilder<ContainerResource> MockLlm =>
        _mockLlm ?? throw new InvalidOperationException("Configure() has not run yet.");

    public IResourceBuilder<AzureAppConfigurationResource> AppConfiguration =>
        _appConfiguration ?? throw new InvalidOperationException("Configure() has not run yet.");

    public IResourceBuilder<ContainerResource> Api =>
        _api ?? throw new InvalidOperationException("Configure() has not run yet.");

    public IResourceBuilder<ContainerResource> Ui =>
        _ui ?? throw new InvalidOperationException("Configure() has not run yet.");

    protected override void RegisterCommands()
    {
        RegisterStartCommand(
            displayName: "Start Search Campaign Infrastructure",
            customHandler: async context =>
            {
                await StartAsync(context.CancellationToken);

                string? mockLlmBaseUrl = null;
                string? litellmBaseUrl = null;
                string? apiGraphQlEndpoint = null;
                string? uiUrl = null;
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

                if (_api is not null)
                {
                    var apiEndpoint = await _api.GetEndpoint("graphql")
                        .GetValueAsync(context.CancellationToken);
                    apiGraphQlEndpoint = string.IsNullOrWhiteSpace(apiEndpoint)
                        ? null
                        : $"{apiEndpoint.TrimEnd('/')}/graphql";
                }

                if (_ui is not null)
                {
                    var uiEndpoint = await _ui.GetEndpoint("http")
                        .GetValueAsync(context.CancellationToken);
                    uiUrl = string.IsNullOrWhiteSpace(uiEndpoint)
                        ? null
                        : uiEndpoint.TrimEnd('/');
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
                        MockLlmApiKey = mockLlmBaseUrl is null ? null : Options.MockLlmApiKey,
                        ApiGraphQlEndpoint = apiGraphQlEndpoint,
                        UiUrl = uiUrl,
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

        foreach (var q in Options.Queues)
        {
            _messaging.AddServiceBusQueue(q.Name)
                .WithProperties(queue =>
                {
                    queue.MaxDeliveryCount = q.MaxDeliveryCount;
                    queue.LockDuration = q.LockDuration;
                });
        }

        _messaging
            .WithParentRelationship(this)
            .WithExplicitStart();

        _appConfiguration = Builder.AddAzureAppConfiguration("appconfiguration")
            .RunAsEmulator(emulator => emulator
                // The emulator disables HMAC by default, but the App Configuration SDK
                // uses HMAC with Aspire's emulator credentials (Id=anonymous) when the
                // connection string's Anonymous=True keyword is not understood.
                .WithEnvironment("Tenant__HmacSha256Enabled", "true")
                .WithEnvironment("Tenant__AccessKeys__0__Id", "anonymous")
                .WithEnvironment("Tenant__AccessKeys__0__Secret", "abcdefghijklmnopqrstuvwxyz1234567890"))
            .WithParentRelationship(this)
            .WithExplicitStart();

        if (Options.StartLiteLlm)
        {
            var sharedContextPath = Path.GetFullPath(
                Path.Combine(Builder.AppHostDirectory, Options.LiteLlmContextRelativePath));

            var tempConfigDir = Path.Combine(Path.GetTempPath(), "aspire-litellm-config");
            Directory.CreateDirectory(tempConfigDir);
            var configContent = """
model_list:
  - model_name: default
    litellm_params:
      model: openai/fake
      api_base: os.environ/MOCK_LLM_API_BASE
      api_key: os.environ/MOCK_LLM_API_KEY

general_settings:
  master_key: os.environ/LITELLM_MASTER_KEY
""";
            File.WriteAllText(
                Path.Combine(tempConfigDir, Options.LiteLlmConfigFileName),
                configContent);

            if (Options.StartMockLlm)
            {
                _mockLlm = Builder
                    .AddContainer(Options.MockLlmResourceName, "ghcr.io/potterluo/gpt-zero:latest")
                    .WithBindMount(sharedContextPath, "/mock", isReadOnly: true)
                    .WithEntrypoint("python")
                    .WithArgs("-u", "/mock/gptzero_mock.py")
                    .WithResourceTypeDisplayName("Mock LLM (gpt-zero)")
                    .WithEnvironment("GPTZERO_HOST", "0.0.0.0")
                    .WithEnvironment("GPTZERO_PORT", Options.MockLlmPort.ToString())
                    .WithEnvironment("GPTZERO_MODELS", Options.MockLlmModelName)
                    .WithEnvironment("GPTZERO_SERVED_MODEL_NAME", Options.MockLlmModelName)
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

            _litellm = Builder
                .AddContainer(Options.LiteLlmResourceName, "ghcr.io/berriai/litellm:main-stable")
                .WithBindMount(tempConfigDir, "/config", isReadOnly: true)
                .WithResourceTypeDisplayName("LiteLLM Proxy")
                .WithEnvironment("LITELLM_MASTER_KEY", Options.MockLlmApiKey)
                .WithHttpEndpoint(targetPort: 4000, name: "http")
                .WithHttpHealthCheck("/health/liveliness")
                .WithArgs("--config", "/config/config.test.yaml", "--port", "4000")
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
            .WithEnvironment("AppConfiguration__Endpoint", _appConfiguration!.Resource.ConnectionStringExpression)
            .WithEnvironment("Telemetry__Level", Options.TelemetryLevel)
            .WithOtlpExporter()
            .WithLifetime(ContainerLifetime.Session)
            .WithParentRelationship(this)
            .WithExplicitStart();

        if (Options.StartLiteLlm)
        {
            _hub
                .WithEnvironment("LiteLLM__BaseUrl", LiteLlm.GetEndpoint("http"))
                .WithEnvironment("LiteLLM__ApiKey", Options.MockLlmApiKey)
                .WaitFor(LiteLlm);
        }

        if (Options.StartApi)
        {
            _api = Builder
                .AddContainer(Options.ApiResourceName, Options.ApiImageName, Options.ImageTag)
                .WithImageRegistry("ghcr.io")
                .WithImagePullPolicy(ImagePullPolicy.Always)
                .WithResourceTypeDisplayName("API")
                .WithReference(Database)
                .WithReference(_messaging!)
                .WithReference(_appConfiguration!)
                .WithEnvironment("AppConfiguration__Endpoint", _appConfiguration!.Resource.ConnectionStringExpression)
                .WithEnvironment(context =>
                {
                    context.EnvironmentVariables["ASPNETCORE_URLS"] = "http://+:8080";
                    context.EnvironmentVariables["ConnectionStrings__reseller"] = Database;
                    context.EnvironmentVariables["Telemetry__Level"] = Options.TelemetryLevel;
                })
                .WithOtlpExporter()
                .WithLifetime(ContainerLifetime.Session)
                .WithParentRelationship(this)
                .WithExplicitStart()
                .WithHttpEndpoint(
                    port: null,
                    targetPort: 8080,
                    name: "graphql")
                .WithHttpHealthCheck("/health", endpointName: "graphql")
                .WithUrlForEndpoint(
                    "graphql",
                    url =>
                    {
                        url.Url = "/graphql";
                        url.DisplayText = "Search Campaign GraphQL";
                    });
        }

        if (Options.StartUi && _api is not null)
        {
            _ui = Builder
                .AddContainer(Options.UiResourceName, Options.UiImageName, Options.ImageTag)
                .WithImageRegistry("ghcr.io")
                .WithImagePullPolicy(ImagePullPolicy.Always)
                .WithResourceTypeDisplayName("UI")
                .WithEnvironment("ASPNETCORE_URLS", "http://+:8080")
                .WithEnvironment(
                    "Api__GraphQlEndpoint",
                    ReferenceExpression.Create($"{_api.GetEndpoint("graphql")}/graphql"))
                .WithLifetime(ContainerLifetime.Session)
                .WithParentRelationship(this)
                .WithExplicitStart()
                .WithHttpEndpoint(
                    port: null,
                    targetPort: 8080,
                    name: "http")
                .WithHttpHealthCheck("/", endpointName: "http")
                .WithUrlForEndpoint(
                    "http",
                    url =>
                    {
                        url.DisplayText = "Search Campaign UI";
                    });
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

        if (_api is not null)
        {
            _api = catalog.SourceKind switch
            {
                CapabilitySourceKind.SolutionFile => _api
                    .WithNuGetConfig(nugetConfig.Value)
                    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
                    .WithEnvironment("Configuration", "Debug")
                    .WithEnvironment("CapabilityProjects", catalog.ApiReferenceList)
                    .WithBindMount(catalog.CapabilitiesHostRoot, "/external", isReadOnly: true),
                CapabilitySourceKind.LockFile => _api
                    .WithNuGetConfig(nugetConfig.Value)
                    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Production")
                    .WithEnvironment("Configuration", "Release")
                    .WithEnvironment("CapabilityPackages", catalog.ApiReferenceList),
                _ => throw new System.Diagnostics.UnreachableException(
                    $"Unsupported source kind: {catalog.SourceKind}")
            };
        }

        if (_ui is not null)
        {
            _ui = catalog.SourceKind switch
            {
                CapabilitySourceKind.SolutionFile => _ui
                    .WithNuGetConfig(nugetConfig.Value)
                    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
                    .WithEnvironment("Configuration", "Debug")
                    .WithEnvironment("CapabilityProjects", catalog.UiReferenceList)
                    .WithBindMount(catalog.CapabilitiesHostRoot, "/external", isReadOnly: true),
                CapabilitySourceKind.LockFile => _ui
                    .WithNuGetConfig(nugetConfig.Value)
                    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Production")
                    .WithEnvironment("Configuration", "Release")
                    .WithEnvironment("CapabilityPackages", catalog.UiReferenceList),
                _ => throw new System.Diagnostics.UnreachableException(
                    $"Unsupported source kind: {catalog.SourceKind}")
            };
        }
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
        var notifications = Services.GetRequiredService<ResourceNotificationService>();

        // The API only needs connection strings to be allocated, not for the
        // database, migrations, or messaging to be fully healthy. It probes
        // dependency connectivity itself via /health and retries internally,
        // so start it as soon as the resources are running.
        await notifications.WaitForResourceAsync(
            Database.Resource.Name,
            KnownResourceStates.Running,
            cancellationToken);

        if (Options.StartMessagingAndHub)
        {
            await StartOnlyAsync(Messaging.Resource, "Failed to start Service Bus messaging.", cancellationToken);
            await StartOnlyAsync(AppConfiguration.Resource, "Failed to start App Configuration.", cancellationToken);
        }

        if (_api is not null)
        {
            await StartOnlyAsync(_api.Resource, "Failed to start Search Campaign API.", cancellationToken);
        }

        // The UI is self-contained and tolerates an unhealthy API; its pages
        // fall back to polling until the API responds.
        if (_ui is not null)
        {
            await StartAndWaitAsync(_ui.Resource, "Failed to start Search Campaign UI.", cancellationToken);
        }

        if (!Options.StartMessagingAndHub)
        {
            return;
        }

        // Messaging must be healthy before workers can consume from it.
        await Task.WhenAll(
            WaitForHealthyAsync(Messaging.Resource, cancellationToken),
            WaitForHealthyAsync(AppConfiguration.Resource, cancellationToken),
            Options.StartLiteLlm ? StartLlmAsync(cancellationToken) : Task.CompletedTask);

        await SeedAppConfigurationAsync(cancellationToken);

        await StartAndWaitAsync(Hub.Resource, "Failed to start Hub workers.", cancellationToken);
    }

    /// <summary>
    /// Seeds the AppHost's "Agents" and "Quartz" configuration sections into
    /// App Configuration. Leaf keys are written using their full configuration
    /// path (e.g. Agents:{Capability}:{Kind}:{Setting} or
    /// Quartz:Jobs:{Job}:{Setting}), so nested jobs, triggers, and arrays
    /// survive the round trip.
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

        foreach (var sectionName in new[] { "Agents", "Quartz" })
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

    private async Task WaitForHealthyAsync(IResource resource, CancellationToken cancellationToken)
    {
        var notifications = Services.GetRequiredService<ResourceNotificationService>();
        await notifications.WaitForResourceHealthyAsync(
            resource.Name,
            WaitBehavior.WaitOnResourceUnavailable,
            cancellationToken);
    }

    private async Task StartLlmAsync(CancellationToken cancellationToken)
    {
        if (Options.StartMockLlm)
        {
            await StartAndWaitAsync(MockLlm.Resource, "Failed to start mock LLM (gpt-zero).", cancellationToken);
        }

        await StartAndWaitAsync(LiteLlm.Resource, "Failed to start LiteLLM proxy.", cancellationToken);
    }

    private async Task StartAndWaitAsync(IResource resource, string failureMessage, CancellationToken cancellationToken)
    {
        var commands = Services.GetRequiredService<ResourceCommandService>();
        var notifications = Services.GetRequiredService<ResourceNotificationService>();

        var result = await commands.ExecuteCommandAsync(
            resource,
            KnownResourceCommands.StartCommand,
            cancellationToken: cancellationToken);

        if (!result.Success)
        {
            throw new InvalidOperationException(result.Message ?? failureMessage);
        }

        await notifications.WaitForResourceAsync(
            resource.Name,
            KnownResourceStates.Running,
            cancellationToken);

        await notifications.WaitForResourceHealthyAsync(
            resource.Name,
            WaitBehavior.WaitOnResourceUnavailable,
            cancellationToken);
    }

    protected override async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        var commands = Services.GetRequiredService<ResourceCommandService>();
        var notifications = Services.GetRequiredService<ResourceNotificationService>();

        if (_ui is not null)
        {
            await StopAndWaitBestEffortAsync(commands, notifications, _ui.Resource, cancellationToken);
        }

        if (_api is not null)
        {
            await StopAndWaitBestEffortAsync(commands, notifications, _api.Resource, cancellationToken);
        }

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

            if (_appConfiguration is not null)
            {
                await StopAndWaitBestEffortAsync(commands, notifications, _appConfiguration.Resource, cancellationToken);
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
