using Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);
builder.AddAjivaCluster();
builder.Build().Run();
