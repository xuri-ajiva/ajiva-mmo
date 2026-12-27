using Aspire.Hosting;
using Engine.Hosting.Core;

var builder = DistributedApplication.CreateBuilder(args);
builder.AddAjivaCluster();
builder.Build().Run();
