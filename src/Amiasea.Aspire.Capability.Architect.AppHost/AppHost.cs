using Amiasea.Aspire.Workflow;
using Aspire.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);

builder.AddParameter("start-reseller-workflow", "true");
builder.AddParameter("start-seed", "true");

// Build the unique database connection string from your base server config.
// Replace 'localhost' with 'host.docker.internal' so Docker containers can
// reach the SQL Server running on the host (post-start.sh launches sqldb on
// the host's port 1433).
var baseConnStr = builder.Configuration.GetConnectionString("sqlserver")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:sqlserver");
var uniqueDbName = $"appdb_{Guid.NewGuid():N}"[..14];

var hostConnStr = baseConnStr.Replace("localhost", "host.docker.internal", StringComparison.OrdinalIgnoreCase);
var appDbCsb = new SqlConnectionStringBuilder(hostConnStr)
{
    InitialCatalog = uniqueDbName
};

// Expose the randomized DB connection string resource
builder.Configuration["ConnectionStrings:appdb"] = appDbCsb.ConnectionString;
var appDb = builder.AddConnectionString("appdb");

builder.AddAmiaseaWorkflows(appDb);

builder.Build().Run();
