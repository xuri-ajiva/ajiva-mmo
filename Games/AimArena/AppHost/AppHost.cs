using Aspire.Hosting;
using Engine.Hosting.Core;

#if DEBUG
const string configuration = "Debug";
#else
const string configuration = "Release";
#endif

var builder = DistributedApplication.CreateBuilder(args);
builder.AddAjivaCluster(new GameDeployment(
    ServerModule: $"../Server/bin/{configuration}/net11.0/AimArena.Server.dll",
    ClientModule: $"../Client/bin/{configuration}/net11.0/AimArena.Client.dll",
    Content: "../Content"));
builder.Build().Run();
