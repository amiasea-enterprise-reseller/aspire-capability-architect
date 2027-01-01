using System.ComponentModel.DataAnnotations;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Amiasea.Aspire.Workflow.Contract;
using Amiasea.Aspire.Workflow;

namespace Amiasea.Aspire.Workflow;

public static class AmiaseaWorkflowsExtensions
{
    public static IDistributedApplicationBuilder AddAmiaseaWorkflows(
        this IDistributedApplicationBuilder builder,
        IResourceBuilder<IResourceWithConnectionString> appDb,
        string appDbHostConnectionString)
    {
        // Normal DI registrations – the whole point of Option 1
        builder.Services
            .AddOptionsWithValidateOnStart<CapabilityCatalogOptions>()
            .BindConfiguration(CapabilityCatalogOptions.SectionName)
            .ValidateDataAnnotations();

        builder.Services.AddSingleton<CapabilityCatalog>();

        builder.Services.AddSingleton(sp =>
        {
            var token = Environment.GetEnvironmentVariable("NUGET_AUTH_TOKEN")
                ?? throw new InvalidOperationException("Environment variable 'NUGET_AUTH_TOKEN' is required.");
            return new NuGetAuthToken(token);
        });

        var engine = new WorkflowEngine(builder);

        // When SchemaGenOnly is set (e.g. --SchemaGenOnly true), only the schema-gen
        // workflow is registered. Useful as a dev-time tool without spinning up the
        // data infrastructure or search campaign workflows.
        var schemaGenOnly = string.Equals(
            builder.Configuration["SchemaGenOnly"], "true", StringComparison.OrdinalIgnoreCase);

        if (schemaGenOnly)
        {
            engine.AddWorkflow<SchemaGenWorkflow, SchemaGenWorkflowOptions>(opts =>
            {
                opts.Name = "schema-gen";
                opts.DisplayName = "GraphQL Schema Generation";
            });
        }
        else
        {
            engine.AddKeyedWorkflow<DataWorkflow, DataWorkflowOptions>("data", opts =>
            {
                opts.Name = "data";
                opts.DisplayName = "Data Infrastructure";
                opts.IsInteractive = true;
                opts.AutoStart = true;
                opts.AppDb = appDb;
                opts.AppDbHostConnectionString = appDbHostConnectionString;
            });

            engine.AddKeyedWorkflow<AppConfigurationWorkflow, AppConfigurationWorkflowOptions>("appconfiguration", opts =>
            {
                opts.Name = "appconfiguration";
                opts.DisplayName = "App Configuration";
                opts.IsInteractive = true;
                opts.AutoStart = true;
            });

            engine.AddKeyedWorkflow<SeedWorkflow, SeedWorkflowOptions>("seed", opts =>
            {
                opts.Name = "seed";
                opts.DisplayName = "Seed";
                opts.IsInteractive = true;
                opts.AutoStart = !string.Equals(
                    builder.Configuration["Parameters:start-seed"], "false", StringComparison.OrdinalIgnoreCase);
            })
            .WaitForWorkflow<DataWorkflow>("data")
            .WaitForWorkflow<AppConfigurationWorkflow>("appconfiguration");

            // ResellerWorkflow auto-starts by default (human users shouldn't have
            // to start it manually). Pass --Parameters:start-reseller-workflow
            // false to opt out (tests should either pass this argument or fix
            // their fixtures to wait for logical readiness, not just started or
            // healthy state).
            var startResellerWorkflow = !string.Equals(
                builder.Configuration["Parameters:start-reseller-workflow"], "false", StringComparison.OrdinalIgnoreCase);

            // No WaitForWorkflow<DataWorkflow>: the search-campaign workflow
            // starts the API as soon as connection strings are allocated and
            // lets the API probe dependency health itself. The data workflow
            // still auto-starts SQL and migrations in the background.
            engine.AddWorkflow<ResellerWorkflow, ResellerWorkflowOptions>(opts =>
            {
                opts.Name = "reseller-workflow";
                opts.DisplayName = "Reseller";
                opts.IsInteractive = true;
                opts.AutoStart = startResellerWorkflow;
            });
        }

        engine.Initialize(builder.Services);

        return builder;
    }
}
