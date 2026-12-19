using VideoProcessing.GrpcService;
using Microsoft.AspNetCore.Server.Kestrel.Core;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options =>
{
    var port = builder.Configuration.GetValue("Grpc:Port", 5001);
    options.ListenLocalhost(port, listenOptions =>
    {
        listenOptions.Protocols = HttpProtocols.Http2;
    });
});

builder.Services.AddGrpc();
builder.Services.AddSingleton<VideoPreflightInspector>();

var app = builder.Build();
app.MapGrpcService<VideoPreflightGrpcService>();
app.Run();
