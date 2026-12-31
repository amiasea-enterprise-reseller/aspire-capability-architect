using Microsoft.Extensions.DependencyInjection;
using Aspire.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Amiasea.Aspire.Workflow;

var builder = DistributedApplication.CreateBuilder(args);

builder.AddParameter("start-reseller-workflow", "true");
builder.AddParameter("start-seed", "true");

// Build connection strings from the shared SQL Server config.
// Replace 'localhost' with 'host.docker.internal' for container connection
// strings so Docker containers can reach the SQL Server running on the host's
// port 1433 (launched by post-start.sh).
var baseConnStr = builder.Configuration.GetConnectionString("sqlserver")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:sqlserver");
var uniqueDbName = $"appdb_{Guid.NewGuid():N}"[..14];

var hostConnStr = baseConnStr.Replace("localhost", "host.docker.internal", StringComparison.OrdinalIgnoreCase);

// Server connection string for the health check: keep 'localhost' so the
// Aspire host process (not running in a container) can reach SQL Server.
// Points to master by default — health check succeeds as soon as SQL Server
// accepts connections, before the randomized DB exists.
var serverCsb = new SqlConnectionStringBuilder(baseConnStr);

// App connection string (unique database per AppHost run, host-reachable from containers).
var appDbCsb = new SqlConnectionStringBuilder(hostConnStr)
{
    InitialCatalog = uniqueDbName
};

// Register the health check against the SQL Server instance (master).
const string sqlHealthCheckName = "external-sql-health";
builder.Services.AddHealthChecks()
    .AddSqlServer(connectionString: serverCsb.ConnectionString, name: sqlHealthCheckName);

// Expose the randomized DB connection string resource with the health check attached.
builder.Configuration["ConnectionStrings:appdb"] = appDbCsb.ConnectionString;
var appDb = builder.AddConnectionString("appdb")
    .WithHealthCheck(sqlHealthCheckName);

builder.AddAmiaseaWorkflows(appDb);

builder.Build().Run();
