using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Amiasea.Aspire.Workflow.Contract;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using JasperFx.Core;

namespace Amiasea.Aspire.Workflow;


public sealed class DataWorkflowOptions : WorkflowOptions
{
  public string ImageTag { get; set; } = "latest";
  public IResourceBuilder<IResourceWithConnectionString> AppDb { get; set; } = null!;
  public string AppDbHostConnectionString { get; set; } = null!;
}

public sealed class DataWorkflow : WorkflowResource<DataWorkflowOptions>
{
  private IResourceBuilder<ContainerResource> Migration { get; set; } = null!;

  public IResourceBuilder<IResourceWithConnectionString> Database { get; private set; } = null!;
  public string HostConnectionString => Options.AppDbHostConnectionString
      ?? throw new InvalidOperationException("AppDbHostConnectionString was not set on DataWorkflowOptions.");

  protected override void RegisterCommands()
  {
    RegisterStartCommand(
        displayName: "Start Data Infrastructure",
        customHandler: async context =>
        {
          await StartAsync(context.CancellationToken);

          var connectionString = await GetConnectionStringAsync(context.CancellationToken);

          return CommandResults.Success(
                  message: "Data infrastructure is ready.",
                  result: JsonSerializer.Serialize(new
                {
                  ConnectionString = connectionString
                }),
                  resultFormat: CommandResultFormat.Json);
        });

    RegisterStopCommand(displayName: "Stop Data Infrastructure");
  }

  /// <summary>
  /// Structural registration only. No DI services or CapabilityCatalog allowed here.
  /// </summary>
  public override void Configure()
  {
    // Use the shared external SQL connection string with a unique database per AppHost run.
    // The appDb resource is registered in AppHost.cs and passed via DataWorkflowOptions.
    Database = Options.AppDb;

    var containerName = ServiceKey is null
        ? "migrations"
        : $"migrations-{ServiceKey.ToString()!.PascalToKebabCase()}";

    // Declare the migration container. Catalog-dependent configuration
    // is applied later in ConfigureResources.
    Migration = Builder
        .AddContainer(containerName, "amiasea/ef-migrations", Options.ImageTag)
        .WithImageRegistry("ghcr.io")
        .WithImagePullPolicy(ImagePullPolicy.Always)
        .WithResourceTypeDisplayName("Database Migrations")
        // Linux Docker does not inject host.docker.internal into child containers;
        // map it to the host gateway so the migration container can reach the
        // externally-published SQL Server (sqldb listens on 0.0.0.0:1433).
        .WithContainerRuntimeArgs(args => args.Args.Add("--add-host=host.docker.internal:host-gateway"))
        .WithEnvironment("SQL_CONNECTION_STRING", Database.Resource.ConnectionStringExpression)
        .WithLifetime(ContainerLifetime.Session)
        .WithParentRelationship(this)
        .WithExplicitStart();
  }

  /// <summary>
  /// Called by WorkflowEngine on BeforeStartEvent.
  /// Safe to resolve services and finish configuring the resource.
  /// </summary>
  protected override void ConfigureResources(IServiceProvider services)
  {
    var catalog = services.GetRequiredService<CapabilityCatalog>();
    var nugetAuthToken = services.GetRequiredService<NuGetAuthToken>();

    Migration = catalog.SourceKind switch
    {
      CapabilitySourceKind.SolutionFile => Migration
          .WithEnvironment("NUGET_AUTH_TOKEN", nugetAuthToken.Value)
          .WithEnvironment("MigrationProjects", catalog.MigrationReferenceList)
          .WithEnvironment("UseArtifactsOutput", "true")
          .WithEnvironment("ArtifactsPath", "/tmp/artifacts")
          .WithBindMount(catalog.CapabilitiesHostRoot, "/external", isReadOnly: true),

      CapabilitySourceKind.LockFile => Migration
          .WithEnvironment("NUGET_AUTH_TOKEN", nugetAuthToken.Value)
          .WithEnvironment("MigrationPackages", catalog.MigrationReferenceList),

      _ => throw new System.Diagnostics.UnreachableException(
          $"Unsupported source kind: {catalog.SourceKind}")
    };
  }

  public async Task<string> GetConnectionStringAsync(CancellationToken cancellationToken = default)
  {
    var connectionString = await Database.Resource
        .ConnectionStringExpression
        .GetValueAsync(cancellationToken);

    if (string.IsNullOrWhiteSpace(connectionString))
    {
      throw new InvalidOperationException("The database connection string is unavailable.");
    }

    return connectionString;
  }

  protected override async Task StartCoreAsync(CancellationToken cancellationToken)
  {
      var commands = Services.GetRequiredService<ResourceCommandService>();
      var notifications = Services.GetRequiredService<ResourceNotificationService>();

      // The connection string is immediately available from the external SQL Server.
      // No SQL container to start or health-check.
      _ = await GetConnectionStringAsync(cancellationToken);

      // Run database migrations and wait for completion.
      var migrationResult = await commands.ExecuteCommandAsync(
          Migration.Resource,
          KnownResourceCommands.StartCommand,
          cancellationToken: cancellationToken);

      if (!migrationResult.Success)
      {
          throw new InvalidOperationException(
              migrationResult.Message ?? "Failed to start database migrations.");
      }

      var migrationEvent = await notifications.WaitForResourceAsync(
          Migration.Resource.Name,
          e => KnownResourceStates.TerminalStates.Contains(e.Snapshot.State?.Text),
          cancellationToken);

      var finalState = migrationEvent.Snapshot.State?.Text;
      var exitCode = migrationEvent.Snapshot.ExitCode;

      if (finalState != KnownResourceStates.Finished &&
          !(finalState == KnownResourceStates.Exited && exitCode is null or 0))
      {
          throw new InvalidOperationException(
              $"Database migrations failed (state: '{finalState}', exit code: {exitCode}).");
      }
  }

  protected override async Task StopCoreAsync(CancellationToken cancellationToken)
  {
      var commands = Services.GetRequiredService<ResourceCommandService>();

      // Migration is a one-shot container; ignore stop failures if it has already exited/finished.
      try
      {
          await commands.ExecuteCommandAsync(
              Migration.Resource,
              KnownResourceCommands.StopCommand,
              cancellationToken: cancellationToken);
      }
      catch
      {
          // Already stopped or not running.
      }

      // Drop the per-run database. Use the host-facing connection string against master,
      // then issue DROP DATABASE. Failures are best-effort — a missing or already-dropped
      // database should not block shutdown.
      try
      {
          var csb = new SqlConnectionStringBuilder(Options.AppDbHostConnectionString)
          {
              InitialCatalog = "master",
              TrustServerCertificate = true
          };

          await using var connection = new SqlConnection(csb.ConnectionString);
          await connection.OpenAsync(cancellationToken);

          var dbName = new SqlConnectionStringBuilder(Options.AppDbHostConnectionString).InitialCatalog;
          var cmd = connection.CreateCommand();
          cmd.CommandText = $"""
              IF EXISTS (SELECT 1 FROM sys.databases WHERE name = N'{dbName}')
              BEGIN
                  ALTER DATABASE [{dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                  DROP DATABASE [{dbName}];
              END
              """;
          await cmd.ExecuteNonQueryAsync(cancellationToken);
      }
      catch
      {
          // Best-effort cleanup — do not fail shutdown if drop fails.
      }
  }
}
