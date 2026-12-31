using Amiasea.Aspire.Workflow;
using Aspire.Hosting;
using Microsoft.Data.SqlClient;

var builder = DistributedApplication.CreateBuilder(args);

builder.AddParameter("start-reseller-workflow", "true");
builder.AddParameter("start-seed", "true");

// Read the shared SQL Server connection string from config, generate a unique
// database name for this AppHost run, and expose it as a connection string
// resource instead of spinning up a SQL Server container for every instance.
var baseConnStr = builder.Configuration.GetConnectionString("sqlserver")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:sqlserver");
var uniqueDbName = $"appdb_{Guid.NewGuid():N}"[..14];
var csb = new SqlConnectionStringBuilder(baseConnStr)
{
    InitialCatalog = uniqueDbName
};
builder.Configuration["ConnectionStrings:appdb"] = csb.ConnectionString;
var appDb = builder.AddConnectionString("appdb");

builder.AddAmiaseaWorkflows(appDb);

builder.Build().Run();
