using Amiasea.Aspire.Workflow;
using Microsoft.Extensions.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

// --start-reseller-workflow controls whether ResellerWorkflow auto-starts.
// Default true: human users shouldn't have to start it manually. Tests should
// pass --Parameters:start-reseller-workflow false to opt out, or fix their
// fixtures to wait for logical readiness, not just started or healthy state.
builder.AddParameter("start-reseller-workflow", "true");

// --start-seed controls whether SeedWorkflow auto-starts.
// Default true: Development should seed. Tests pass --Parameters:start-seed false.
builder.AddParameter("start-seed", "true");

builder.AddAmiaseaWorkflows();

builder.Build().Run();
