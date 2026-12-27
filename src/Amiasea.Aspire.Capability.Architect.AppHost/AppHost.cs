using Amiasea.Aspire.Workflow;
using Microsoft.Extensions.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

builder.AddAmiaseaWorkflows();

builder.Build().Run();
