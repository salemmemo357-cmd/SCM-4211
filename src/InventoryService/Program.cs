using InventoryService.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddGrpc();
builder.Services.AddSingleton<InventoryStore>();

var app = builder.Build();

app.MapGrpcService<InventoryGrpcService>();
app.MapGet("/", () => "InventoryService (Service B - scm-4211) gRPC endpoint is running. Use a gRPC client over HTTP/2 (h2c).");

app.Run();

public partial class Program { }
