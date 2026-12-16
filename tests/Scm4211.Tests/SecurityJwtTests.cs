extern alias InventorySvc;
extern alias OrderSvc;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using OrderSvc::OrderService.Models;

namespace Scm4211.Tests;

public sealed class SecurityJwtTests : IAsyncLifetime
{
    private WebApplicationFactory<InventorySvc::Program> _inventoryFactory = null!;
    private WebApplicationFactory<OrderSvc::Program> _orderFactory = null!;
    private HttpClient _anonClient = null!;
    private HttpClient _adminClient = null!;

    public Task InitializeAsync()
    {
        _inventoryFactory = new WebApplicationFactory<InventorySvc::Program>();
        var inventoryHandler = _inventoryFactory.Server.CreateHandler();
        var inventoryBaseAddress = _inventoryFactory.Server.BaseAddress;

        _orderFactory = TestJwtHelper.CreateOrderServiceFactory(inventoryHandler, inventoryBaseAddress);
        _anonClient = _orderFactory.CreateClient();

        _adminClient = _orderFactory.CreateClient();
        _adminClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", TestJwtHelper.CreateAdminToken());

        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _anonClient.Dispose();
        _adminClient.Dispose();
        await _orderFactory.DisposeAsync();
        await _inventoryFactory.DisposeAsync();
    }

    [Fact]
    public async Task RestEndpoints_WithMissingToken_Return401AndLeaveStateUnchanged()
    {
        await _adminClient.PostAsync("/api/reset", null);

        var responses = new[]
        {
            await _anonClient.GetAsync("/api/orders"),
            await _anonClient.PostAsJsonAsync("/api/orders", new CreateOrderRequest
            {
                CustomerName = "Unauth User",
                ResourceId = "4211-R2",
                Quantity = 5
            }),
            await _anonClient.PutAsJsonAsync("/api/orders/ORD-1234", new UpdateOrderRequest
            {
                CustomerName = "Unauth User",
                ResourceId = "4211-R2",
                Quantity = 5
            }),
            await _anonClient.DeleteAsync("/api/orders/ORD-1234"),
            await _anonClient.GetAsync("/api/inventory"),
            await _anonClient.PostAsync("/api/reset", null)
        };

        foreach (var resp in responses)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            var err = await resp.Content.ReadFromJsonAsync<ApiErrorResponse>();
            Assert.Equal("UNAUTHORIZED", err!.Code);
        }

        var orders = await _adminClient.GetFromJsonAsync<List<OrderResponse>>("/api/orders");
        Assert.Empty(orders!);
        var inventory = await _adminClient.GetFromJsonAsync<List<ResourceAvailabilityResponse>>("/api/inventory");
        Assert.Equal(4236, inventory!.Single(r => r.ResourceId == "4211-R2").AvailableCapacity);
    }

    [Theory]
    [InlineData("invalid-signature")]
    [InlineData("malformed")]
    [InlineData("expired")]
    [InlineData("wrong-issuer")]
    [InlineData("wrong-audience")]
    public async Task RestEndpoints_WithInvalidJwtClaimsOrSignature_Return401AndLeaveStateUnchanged(string caseType)
    {
        await _adminClient.PostAsync("/api/reset", null);

        var token = caseType switch
        {
            "invalid-signature" => TestJwtHelper.CreateToken(
                role: "Admin",
                signingKey: "CompletelyWrongSigningKey_AtLeast32BytesLong!"),
            "malformed" => "not.a.valid-jwt",
            "expired" => TestJwtHelper.CreateToken(role: "Admin", expiresMinutes: -10),
            "wrong-issuer" => TestJwtHelper.CreateToken(role: "Admin", issuer: "untrusted-issuer"),
            "wrong-audience" => TestJwtHelper.CreateToken(role: "Admin", audience: "wrong-api"),
            _ => throw new ArgumentOutOfRangeException(nameof(caseType))
        };

        using var client = _orderFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var postResp = await client.PostAsJsonAsync("/api/orders", new CreateOrderRequest
        {
            CustomerName = "Bad Token User",
            ResourceId = "4211-R1",
            Quantity = 10
        });

        Assert.Equal(HttpStatusCode.Unauthorized, postResp.StatusCode);
        var err = await postResp.Content.ReadFromJsonAsync<ApiErrorResponse>();
        Assert.Equal("UNAUTHORIZED", err!.Code);

        var orders = await _adminClient.GetFromJsonAsync<List<OrderResponse>>("/api/orders");
        Assert.Empty(orders!);
        var inventory = await _adminClient.GetFromJsonAsync<List<ResourceAvailabilityResponse>>("/api/inventory");
        Assert.Equal(4231, inventory!.Single(r => r.ResourceId == "4211-R1").AvailableCapacity);
    }

    [Fact]
    public async Task WebSocketHandshake_RejectsMissingOrInvalidTokens_AndAcceptsValidTokens()
    {
        await _adminClient.PostAsync("/api/reset", null);

        var wsUri = new Uri(_orderFactory.Server.BaseAddress!, "/ws/notifications");

        // 1. Missing token -> handshake rejected (401)
        await AssertWebSocketRejectedAsync(wsUri, bearerToken: null);

        // 2. Expired token -> handshake rejected (401)
        var expired = TestJwtHelper.CreateToken(role: "User", expiresMinutes: -5);
        await AssertWebSocketRejectedAsync(wsUri, expired);

        // 3. Invalid signature -> handshake rejected (401)
        var badSig = TestJwtHelper.CreateToken(role: "User", signingKey: "WrongSigningKey_MinimumLength32Bytes!!");
        await AssertWebSocketRejectedAsync(wsUri, badSig);

        // 4. Wrong issuer -> handshake rejected (401)
        var wrongIss = TestJwtHelper.CreateToken(role: "User", issuer: "bad-issuer");
        await AssertWebSocketRejectedAsync(wsUri, wrongIss);

        // 5. Wrong audience -> handshake rejected (401)
        var wrongAud = TestJwtHelper.CreateToken(role: "User", audience: "bad-audience");
        await AssertWebSocketRejectedAsync(wsUri, wrongAud);

        // 6. Valid token via Authorization header -> accepted & subscribes cleanly
        var validUserToken = TestJwtHelper.CreateUserToken();
        var wsClient = _orderFactory.Server.CreateWebSocketClient();
        wsClient.ConfigureRequest = req => req.Headers.Authorization = $"Bearer {validUserToken}";
        using (var ws = await wsClient.ConnectAsync(wsUri, CancellationToken.None))
        {
            await SendTextAsync(ws, """{"action":"subscribe","resourceId":"4211-R1"}""");
            using var ack = JsonDocument.Parse(await ReceiveTextAsync(ws));
            Assert.Equal("ack", ack.RootElement.GetProperty("type").GetString());
            Assert.Equal("4211-R1", ack.RootElement.GetProperty("resourceId").GetString());
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
        }

        // 7. Valid token via ?access_token= query parameter -> accepted
        var queryWsUri = new Uri(_orderFactory.Server.BaseAddress!, $"/ws/notifications?access_token={Uri.EscapeDataString(validUserToken)}");
        var queryWsClient = _orderFactory.Server.CreateWebSocketClient();
        using (var ws = await queryWsClient.ConnectAsync(queryWsUri, CancellationToken.None))
        {
            await SendTextAsync(ws, """{"action":"subscribe","resourceId":"4211-R2"}""");
            using var ack = JsonDocument.Parse(await ReceiveTextAsync(ws));
            Assert.Equal("ack", ack.RootElement.GetProperty("type").GetString());
            Assert.Equal("4211-R2", ack.RootElement.GetProperty("resourceId").GetString());
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
        }
    }

    [Fact]
    public async Task RoleRestrictions_NonAdminCanPostAndGet_ButGets403OnPutAndDelete_LeavingStateUnchanged()
    {
        await _adminClient.PostAsync("/api/reset", null);

        using var userClient = _orderFactory.CreateClient();
        userClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", TestJwtHelper.CreateUserToken());

        // Non-admin POST -> 201 Created
        var createResp = await userClient.PostAsJsonAsync("/api/orders", new CreateOrderRequest
        {
            CustomerName = "Regular User",
            ResourceId = "4211-R2",
            Quantity = 10
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = await createResp.Content.ReadFromJsonAsync<OrderResponse>();
        Assert.Equal(4226, created!.RemainingResourceCapacity);

        // Non-admin GET -> 200 OK
        var getResp = await userClient.GetAsync($"/api/orders/{created.Id}");
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);

        // Non-admin PUT -> 403 Forbidden (state must stay unchanged)
        var putForbidden = await userClient.PutAsJsonAsync($"/api/orders/{created.Id}", new UpdateOrderRequest
        {
            CustomerName = "Escalation Attempt",
            ResourceId = "4211-R2",
            Quantity = 50
        });
        Assert.Equal(HttpStatusCode.Forbidden, putForbidden.StatusCode);
        var putErr = await putForbidden.Content.ReadFromJsonAsync<ApiErrorResponse>();
        Assert.Equal("FORBIDDEN", putErr!.Code);

        // Non-admin DELETE -> 403 Forbidden (state must stay unchanged)
        var deleteForbidden = await userClient.DeleteAsync($"/api/orders/{created.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, deleteForbidden.StatusCode);
        var delErr = await deleteForbidden.Content.ReadFromJsonAsync<ApiErrorResponse>();
        Assert.Equal("FORBIDDEN", delErr!.Code);

        // Verify order and inventory remained untouched after 403 rejections
        var fetched = await _adminClient.GetFromJsonAsync<OrderResponse>($"/api/orders/{created.Id}");
        Assert.Equal(10, fetched!.Quantity);
        Assert.Equal("Regular User", fetched.CustomerName);

        var inv = await _adminClient.GetFromJsonAsync<List<ResourceAvailabilityResponse>>("/api/inventory");
        Assert.Equal(4226, inv!.Single(r => r.ResourceId == "4211-R2").AvailableCapacity);

        // Admin PUT -> 200 OK
        var adminPut = await _adminClient.PutAsJsonAsync($"/api/orders/{created.Id}", new UpdateOrderRequest
        {
            CustomerName = "Admin Approved",
            ResourceId = "4211-R2",
            Quantity = 25
        });
        Assert.Equal(HttpStatusCode.OK, adminPut.StatusCode);
        var updated = await adminPut.Content.ReadFromJsonAsync<OrderResponse>();
        Assert.Equal(4211, updated!.RemainingResourceCapacity);

        // Admin DELETE -> 200 OK (restores 4236)
        var adminDel = await _adminClient.DeleteAsync($"/api/orders/{created.Id}");
        Assert.Equal(HttpStatusCode.OK, adminDel.StatusCode);
        var deleted = await adminDel.Content.ReadFromJsonAsync<DeleteOrderResponse>();
        Assert.Equal(4236, deleted!.RemainingResourceCapacity);
    }

    [Fact]
    public async Task HealthEndpoint_AllowsAnonymous_AndSoapRemainsInternalWithoutJwt()
    {
        var healthResp = await _anonClient.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);

        var wsdlResp = await _anonClient.GetAsync("/soap/availability?wsdl");
        Assert.Equal(HttpStatusCode.OK, wsdlResp.StatusCode);
    }

    private async Task AssertWebSocketRejectedAsync(Uri wsUri, string? bearerToken)
    {
        var wsClient = _orderFactory.Server.CreateWebSocketClient();
        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            wsClient.ConfigureRequest = req => req.Headers.Authorization = $"Bearer {bearerToken}";
        }

        // TestServer throws InvalidOperationException when status code is 401 instead of 101 Switching Protocols.
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => wsClient.ConnectAsync(wsUri, CancellationToken.None));
        Assert.True(ex is InvalidOperationException or WebSocketException, $"Unexpected exception: {ex}");

        // Also confirm the raw HTTP status code on /ws/notifications is 401 Unauthorized.
        using var req = new HttpRequestMessage(HttpMethod.Get, wsUri);
        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }
        using var httpResp = await _anonClient.SendAsync(req);
        Assert.Equal(HttpStatusCode.Unauthorized, httpResp.StatusCode);
    }

    private static async Task SendTextAsync(WebSocket socket, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
    }

    private static async Task<string> ReceiveTextAsync(WebSocket socket)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token);
            if (result.Count > 0)
            {
                ms.Write(buffer, 0, result.Count);
            }
        }
        while (!result.EndOfMessage);

        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
