using Amiasea.Aspire.Workflow;
using Aspire.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

var builder = DistributedApplication.CreateBuilder(args);

builder.AddParameter("start-reseller-workflow", "true");
builder.AddParameter("start-seed", "true");

// 1. Build the unique database connection string from your base server config
var baseConnStr = builder.Configuration.GetConnectionString("sqlserver")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:sqlserver");
var uniqueDbName = $"appdb_{Guid.NewGuid():N}"[..14];

var serverCsb = new SqlConnectionStringBuilder(baseConnStr); // Points to 'master' by default
var appDbCsb = new SqlConnectionStringBuilder(baseConnStr)
{
    InitialCatalog = uniqueDbName
};

// 2. Register the health check against the SQL Server instance ('master')
const string sqlHealthCheckName = "external-sql-health";
builder.Services.AddHealthChecks()
    .AddSqlServer(connectionString: serverCsb.ConnectionString, name: sqlHealthCheckName);

// 3. Expose the randomized DB connection string and attach the health check
builder.Configuration["ConnectionStrings:appdb"] = appDbCsb.ConnectionString;
var appDb = builder.AddConnectionString("appdb")
    .WithHealthCheck(sqlHealthCheckName);

builder.AddAmiaseaWorkflows(appDb);

builder.Build().Run();
