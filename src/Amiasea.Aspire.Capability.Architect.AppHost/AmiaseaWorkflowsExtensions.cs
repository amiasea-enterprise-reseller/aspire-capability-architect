using System.ComponentModel.DataAnnotations;
using Aspire.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Amiasea.Aspire.Workflow.Contract;
using Amiasea.Aspire.Workflow;

namespace Amiasea.Aspire.Workflow;

public static class AmiaseaWorkflowsExtensions
{
    public static IDistributedApplicationBuilder AddAmiaseaWorkflows(
        this IDistributedApplicationBuilder builder)
    {
        // Normal DI registrations – the whole point of Option 1
        builder.Services
            .AddOptionsWithValidateOnStart<CapabilityCatalogOptions>()
            .BindConfiguration(CapabilityCatalogOptions.SectionName)
            .ValidateDataAnnotations();

        builder.Services.AddSingleton<CapabilityCatalog>();

        builder.AddParameter("nuget-config-path");

        builder.Services.AddSingleton(sp =>
        {
            var path = sp.GetRequiredService<IConfiguration>()["Parameters:nuget-config-path"]
                ?? throw new InvalidOperationException("Parameter 'nuget-config-path' is required.");
            return new NuGetConfigPath(path);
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
            });

            // No WaitForWorkflow<DataWorkflow>: the search-campaign workflow
            // starts the API as soon as connection strings are allocated and
            // lets the API probe dependency health itself. The data workflow
            // still auto-starts SQL and migrations in the background.
            engine.AddWorkflow<SearchCampaignWorkflow, SearchCampaignWorkflowOptions>(opts =>
            {
                opts.Name = "search-campaign";
                opts.DisplayName = "Search Campaign";
                opts.IsInteractive = true;
            });
        }

        engine.Initialize(builder.Services);

        return builder;
    }
}
