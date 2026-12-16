extern alias InventorySvc;
extern alias OrderSvc;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OrderSvc::OrderService.Models;
using OrderSvc::Scm4211.Contracts.Inventory;

namespace Scm4211.Tests;

public sealed class OrderServiceEndToEndTests : IAsyncLifetime
{
    private WebApplicationFactory<InventorySvc::Program> _inventoryFactory = null!;
    private WebApplicationFactory<OrderSvc::Program> _orderFactory = null!;
    private HttpClient _client = null!;

    public Task InitializeAsync()
    {
        _inventoryFactory = new WebApplicationFactory<InventorySvc::Program>();
        var inventoryHandler = _inventoryFactory.Server.CreateHandler();
        var inventoryBaseAddress = _inventoryFactory.Server.BaseAddress;

        _orderFactory = TestJwtHelper.CreateOrderServiceFactory(inventoryHandler, inventoryBaseAddress);

        _client = _orderFactory.CreateClient();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestJwtHelper.CreateAdminToken());
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _orderFactory.DisposeAsync();
        await _inventoryFactory.DisposeAsync();
    }

    [Fact]
    public async Task RestCrudLifecycle_ReserveAdjustRelease_WorksEndToEnd()
    {
        var resetResp = await _client.PostAsync("/api/reset", null);
        Assert.Equal(HttpStatusCode.OK, resetResp.StatusCode);

        // 1. POST Create Order on 4211-R2 (4236 -> 4226)
        var createResp = await _client.PostAsJsonAsync("/api/orders", new CreateOrderRequest
        {
            CustomerName = "Alice Smith",
            ResourceId = "4211-R2",
            Quantity = 10
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        Assert.NotNull(createResp.Headers.Location);

        var created = await createResp.Content.ReadFromJsonAsync<OrderResponse>();
        Assert.NotNull(created);
        Assert.Equal("Confirmed", created.Status);
        Assert.Equal(4226, created.RemainingResourceCapacity);

        // 2. GET by ID
        var getResp = await _client.GetAsync($"/api/orders/{created.Id}");
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        var fetched = await getResp.Content.ReadFromJsonAsync<OrderResponse>();
        Assert.Equal(created.Id, fetched!.Id);
        Assert.Equal(10, fetched.Quantity);

        // 3. PUT Update Order (4211-R2 qty 10 -> 4211-R2 qty 25, remaining 4211)
        var putResp = await _client.PutAsJsonAsync($"/api/orders/{created.Id}", new UpdateOrderRequest
        {
            CustomerName = "Alice Updated",
            ResourceId = "4211-R2",
            Quantity = 25
        });
        Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);
        var updated = await putResp.Content.ReadFromJsonAsync<OrderResponse>();
        Assert.Equal("Updated", updated!.Status);
        Assert.Equal(25, updated.Quantity);
        Assert.Equal(4211, updated.RemainingResourceCapacity);

        // 4. DELETE Cancel Order -> releases 25 back to 4236
        var delResp = await _client.DeleteAsync($"/api/orders/{created.Id}");
        Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);
        var deleted = await delResp.Content.ReadFromJsonAsync<DeleteOrderResponse>();
        Assert.Equal("Cancelled", deleted!.Status);
        Assert.Equal(25, deleted.ReleasedQuantity);
        Assert.Equal(4236, deleted.RemainingResourceCapacity);

        // 5. GET after DELETE -> 404
        var getAfterDelete = await _client.GetAsync($"/api/orders/{created.Id}");
        Assert.Equal(HttpStatusCode.NotFound, getAfterDelete.StatusCode);
    }

    [Fact]
    public async Task BusinessRule_Resource1MustRetainAtLeast2Units_EnforcedOnCreateAndUpdate()
    {
        await _client.PostAsync("/api/reset", null);

        // Attempting to reserve 4230 of 4231 on 4211-R1 leaves 1 (< 2) -> 422 UnprocessableEntity
        var invalidCreate = await _client.PostAsJsonAsync("/api/orders", new CreateOrderRequest
        {
            CustomerName = "Bob",
            ResourceId = "4211-R1",
            Quantity = 4230
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidCreate.StatusCode);

        // Inventory must remain untouched at 4231
        var invAfterFail = await _client.GetFromJsonAsync<List<ResourceAvailabilityResponse>>("/api/inventory");
        Assert.Equal(4231, invAfterFail!.Single(r => r.ResourceId == "4211-R1").AvailableCapacity);

        // Reserving exactly 4229 leaves 2 (>= 2) -> 201 Created
        var validCreate = await _client.PostAsJsonAsync("/api/orders", new CreateOrderRequest
        {
            CustomerName = "Bob",
            ResourceId = "4211-R1",
            Quantity = 4229
        });
        Assert.Equal(HttpStatusCode.Created, validCreate.StatusCode);
        var created = await validCreate.Content.ReadFromJsonAsync<OrderResponse>();
        Assert.Equal(2, created!.RemainingResourceCapacity);

        // Updating that order from 4229 to 4230 would leave 1 (< 2) -> 422 UnprocessableEntity, state unchanged
        var invalidUpdate = await _client.PutAsJsonAsync($"/api/orders/{created.Id}", new UpdateOrderRequest
        {
            CustomerName = "Bob",
            ResourceId = "4211-R1",
            Quantity = 4230
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidUpdate.StatusCode);

        var orderCheck = await _client.GetFromJsonAsync<OrderResponse>($"/api/orders/{created.Id}");
        Assert.Equal(4229, orderCheck!.Quantity);

        var invCheck = await _client.GetFromJsonAsync<List<ResourceAvailabilityResponse>>("/api/inventory");
        Assert.Equal(2, invCheck!.Single(r => r.ResourceId == "4211-R1").AvailableCapacity);

        // Reducing quantity from 4229 to 4200 leaves 31 (>= 2) -> 200 OK
        var validUpdate = await _client.PutAsJsonAsync($"/api/orders/{created.Id}", new UpdateOrderRequest
        {
            CustomerName = "Bob",
            ResourceId = "4211-R1",
            Quantity = 4200
        });
        Assert.Equal(HttpStatusCode.OK, validUpdate.StatusCode);
        var updated = await validUpdate.Content.ReadFromJsonAsync<OrderResponse>();
        Assert.Equal(31, updated!.RemainingResourceCapacity);
    }

    [Fact]
    public async Task ValidationAndInsufficientCapacity_ReturnProperStatusCodesAndLeaveStateUnchanged()
    {
        await _client.PostAsync("/api/reset", null);

        // Invalid quantity (0) -> 400 Bad Request
        var badInput = await _client.PostAsync("/api/orders",
            new StringContent("""{"customerName":"A","resourceId":"4211-R2","quantity":0}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, badInput.StatusCode);

        // Unknown resource -> 404 Not Found
        var missingRes = await _client.PostAsJsonAsync("/api/orders", new CreateOrderRequest
        {
            CustomerName = "Charlie",
            ResourceId = "4211-UNKNOWN",
            Quantity = 1
        });
        Assert.Equal(HttpStatusCode.NotFound, missingRes.StatusCode);

        // Over-capacity on 4211-R3 (available 4241, request 4242) -> 409 Conflict
        var overCapacity = await _client.PostAsJsonAsync("/api/orders", new CreateOrderRequest
        {
            CustomerName = "Charlie",
            ResourceId = "4211-R3",
            Quantity = 4242
        });
        Assert.Equal(HttpStatusCode.Conflict, overCapacity.StatusCode);

        var orders = await _client.GetFromJsonAsync<List<OrderResponse>>("/api/orders");
        Assert.Empty(orders!);
    }

    [Fact]
    public async Task WhenGrpcServiceFails_OrderServiceReturns503AndLeavesStateUnchanged()
    {
        // Configure an OrderService instance pointing at an unreachable gRPC port
        await using var failingOrderFactory = new WebApplicationFactory<OrderSvc::Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Jwt:SigningKey"] = TestJwtHelper.RuntimeTestSigningKey,
                        ["Jwt:Issuer"] = TestJwtHelper.Issuer,
                        ["Jwt:Audience"] = TestJwtHelper.Audience
                    });
                });
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<InventoryGrpc.InventoryGrpcClient>();
                    services.AddGrpcClient<InventoryGrpc.InventoryGrpcClient>(options =>
                    {
                        options.Address = new Uri("http://127.0.0.1:59999");
                    })
                    .ConfigurePrimaryHttpMessageHandler(() => new FailingHttpMessageHandler());
                });
            });

        using var failingClient = failingOrderFactory.CreateClient();
        failingClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestJwtHelper.CreateAdminToken());

        var postResp = await failingClient.PostAsJsonAsync("/api/orders", new CreateOrderRequest
        {
            CustomerName = "Dana",
            ResourceId = "4211-R2",
            Quantity = 5
        });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, postResp.StatusCode);

        var orders = await failingClient.GetFromJsonAsync<List<OrderResponse>>("/api/orders");
        Assert.Empty(orders!);
    }

    [Fact]
    public async Task OpenApiSwaggerDocument_IncludesEndpointsAndRequestResponseExamples()
    {
        var swaggerJson = await _client.GetStringAsync("/swagger/v1/swagger.json");
        using var doc = JsonDocument.Parse(swaggerJson);

        var paths = doc.RootElement.GetProperty("paths");
        Assert.True(paths.TryGetProperty("/api/orders", out var ordersPath));
        Assert.True(paths.TryGetProperty("/api/orders/{id}", out var orderByIdPath));
        Assert.True(paths.TryGetProperty("/api/inventory", out _));
        Assert.True(paths.TryGetProperty("/api/reset", out _));

        // Verify POST /api/orders has request and response examples
        var postOp = ordersPath.GetProperty("post");
        Assert.True(postOp.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").TryGetProperty("example", out _));
        Assert.True(postOp.GetProperty("responses").GetProperty("201").GetProperty("content").GetProperty("application/json").TryGetProperty("example", out _));
        Assert.True(postOp.GetProperty("responses").GetProperty("422").GetProperty("content").GetProperty("application/json").TryGetProperty("example", out _));

        // Verify PUT /api/orders/{id} has request and response examples
        var putOp = orderByIdPath.GetProperty("put");
        Assert.True(putOp.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").TryGetProperty("example", out _));
        Assert.True(putOp.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").TryGetProperty("example", out _));

        // Verify Bearer JWT security scheme is documented in OpenAPI
        Assert.True(doc.RootElement.GetProperty("components").GetProperty("securitySchemes").TryGetProperty("Bearer", out _));
    }

    private sealed class FailingHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            throw new HttpRequestException("Simulated gRPC connection failure.");
        }
    }
}
