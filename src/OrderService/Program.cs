using System.Reflection;
using CoreWCF;
using CoreWCF.Configuration;
using CoreWCF.Description;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi.Models;
using OrderService.Models;
using OrderService.Security;
using OrderService.Services;
using OrderService.Soap;
using OrderService.Swagger;
using OrderService.WebSockets;
using Scm4211.Contracts.Inventory;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers()
    .ConfigureApiBehaviorOptions(options =>
    {
        options.InvalidModelStateResponseFactory = context =>
        {
            var errors = context.ModelState.Values
                .SelectMany(v => v.Errors)
                .Select(e => string.IsNullOrWhiteSpace(e.ErrorMessage) ? "Invalid input." : e.ErrorMessage)
                .ToList();

            var response = new ApiErrorResponse
            {
                Status = StatusCodes.Status400BadRequest,
                Code = "VALIDATION_ERROR",
                Title = "Invalid order request",
                Detail = string.Join(" ", errors)
            };

            return new BadRequestObjectResult(response);
        };
    });

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "SCM-4211 Retail Order Service API (Service A)",
        Version = "v1",
        Description = "Student ID: 2124210 | Assignment Number (N): 4211 | Project: Retail (Order / Inventory). " +
                      "Business Rule: Resource 4211-R1 must retain at least 2 units. " +
                      "Exposes REST (/api/*), SOAP 1.1 (/soap/availability?wsdl), and WebSocket (/ws/notifications) over HTTP/1.1, " +
                      "calling InventoryService (Service B) over gRPC (HTTP/2)."
    });

    var xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
    if (File.Exists(xmlPath))
    {
        options.IncludeXmlComments(xmlPath);
    }

    options.OperationFilter<SwaggerExamplesFilter>();

    var bearerScheme = new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Description = "Enter a signed JWT Bearer token (e.g. Bearer {token}).",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Reference = new OpenApiReference
        {
            Type = ReferenceType.SecurityScheme,
            Id = "Bearer"
        }
    };
    options.AddSecurityDefinition("Bearer", bearerScheme);
    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        [bearerScheme] = Array.Empty<string>()
    });
});

builder.Services.AddJwtSecurity();

var inventoryGrpcAddress = builder.Configuration["Services:InventoryGrpcUrl"] ?? "http://localhost:5002";
builder.Services.AddGrpcClient<InventoryGrpc.InventoryGrpcClient>(options =>
{
    options.Address = new Uri(inventoryGrpcAddress);
});

builder.Services.AddServiceModelServices();
builder.Services.AddServiceModelMetadata();

builder.Services.AddSingleton<WebSocketNotificationHub>();
builder.Services.AddSingleton<OrderManager>();
builder.Services.AddSingleton<OrderAvailabilitySoapService>();

var app = builder.Build();

app.UseSwagger();
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("/swagger/v1/swagger.json", "SCM-4211 OrderService v1");
    options.RoutePrefix = "swagger";
});

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30)
});

app.UseAuthentication();
app.UseAuthorization();

app.Map("/ws/notifications", async context =>
{
    var hub = context.RequestServices.GetRequiredService<WebSocketNotificationHub>();
    await hub.HandleConnectionAsync(context);
}).RequireAuthorization();

app.MapControllers();
app.MapGet("/health", () => Results.Ok(new { status = "Healthy", service = "OrderService", @namespace = "scm-4211" })).AllowAnonymous();
app.MapGet("/", () => Results.Redirect("/swagger")).AllowAnonymous();

app.UseServiceModel(serviceBuilder =>
{
    serviceBuilder.AddService<OrderAvailabilitySoapService>(options =>
    {
        options.DebugBehavior.IncludeExceptionDetailInFaults = true;
    });
    serviceBuilder.AddServiceEndpoint<OrderAvailabilitySoapService, IOrderAvailabilitySoapService>(
        new BasicHttpBinding(CoreWCF.Channels.BasicHttpSecurityMode.None),
        "/soap/availability");

    var serviceMetadataBehavior = app.Services.GetRequiredService<ServiceMetadataBehavior>();
    serviceMetadataBehavior.HttpGetEnabled = true;
});

app.Run();

public partial class Program { }
