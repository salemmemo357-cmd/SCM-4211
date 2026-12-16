extern alias InventorySvc;
extern alias OrderSvc;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Mvc.Testing;
using OrderSvc::OrderService.Models;

namespace Scm4211.Tests;

public sealed class SoapAndWebSocketTests : IAsyncLifetime
{
    private WebApplicationFactory<InventorySvc::Program> _inventoryFactory = null!;
    private WebApplicationFactory<OrderSvc::Program> _orderFactory = null!;
    private HttpClient _client = null!;
    private HttpClient _soapClient = null!;

    public Task InitializeAsync()
    {
        _inventoryFactory = new WebApplicationFactory<InventorySvc::Program>();
        var inventoryHandler = _inventoryFactory.Server.CreateHandler();
        var inventoryBaseAddress = _inventoryFactory.Server.BaseAddress;

        _orderFactory = TestJwtHelper.CreateOrderServiceFactory(inventoryHandler, inventoryBaseAddress);

        _client = _orderFactory.CreateClient();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestJwtHelper.CreateAdminToken());

        // SOAP stays internal without requiring JWT
        _soapClient = _orderFactory.CreateClient();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _soapClient.Dispose();
        _client.Dispose();
        await _orderFactory.DisposeAsync();
        await _inventoryFactory.DisposeAsync();
    }

    [Fact]
    public async Task SoapEndpoint_ExposesWsdl_ReflectsRestTransaction_AndReturnsFaultOnInvalidResource()
    {
        await _client.PostAsync("/api/reset", null);

        // 1. Verify WSDL contract is exposed (without JWT on internal SOAP endpoint)
        var wsdlResponse = await _soapClient.GetAsync("/soap/availability?wsdl");
        Assert.Equal(HttpStatusCode.OK, wsdlResponse.StatusCode);
        var wsdl = await wsdlResponse.Content.ReadAsStringAsync();
        Assert.Contains("definitions", wsdl);
        Assert.Contains("GetResourceAvailability", wsdl);

        // 2. Create a REST order on 4211-R1 for 7 units (4231 -> 4224)
        var createResp = await _client.PostAsJsonAsync("/api/orders", new CreateOrderRequest
        {
            CustomerName = "SOAP Verify",
            ResourceId = "4211-R1",
            Quantity = 7
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);

        // 3. Query SOAP 1.1 endpoint for 4211-R1
        var (validStatus, validBody) = await SendSoapRequestAsync("4211-R1");
        Assert.Equal(HttpStatusCode.OK, validStatus);

        var validDoc = XDocument.Parse(validBody);
        var values = validDoc.Descendants().ToDictionary(e => e.Name.LocalName, e => e.Value);
        Assert.Equal("4211-R1", values["ResourceId"]);
        Assert.Equal("4231", values["InitialCapacity"]);
        Assert.Equal("4224", values["AvailableCapacity"]);
        Assert.Equal("7", values["ReservedCapacity"]);
        Assert.Equal("2", values["MinimumRetainedUnits"]);

        // 4. Query SOAP 1.1 endpoint for invalid resource ID -> SOAP Fault
        var (faultStatus, faultBody) = await SendSoapRequestAsync("4211-INVALID");
        Assert.Equal(HttpStatusCode.InternalServerError, faultStatus);

        var faultDoc = XDocument.Parse(faultBody);
        var faultNodes = faultDoc.Descendants().Where(e => e.Name.LocalName == "Fault").ToList();
        Assert.NotEmpty(faultNodes);
        Assert.Contains("4211-INVALID", faultBody);
    }

    [Fact]
    public async Task WebSocketEndpoint_ValidatesSubscriptions_AndStreamsCreatedUpdatedCancelledEventsOnSameConnection()
    {
        await _client.PostAsync("/api/reset", null);

        var wsClient = _orderFactory.Server.CreateWebSocketClient();
        wsClient.ConfigureRequest = req =>
            req.Headers.Authorization = $"Bearer {TestJwtHelper.CreateUserToken()}";
        var wsUri = new Uri(_orderFactory.Server.BaseAddress!, "/ws/notifications");
        using var ws = await wsClient.ConnectAsync(wsUri, CancellationToken.None);

        // 1. Invalid JSON -> validation error
        await SendTextAsync(ws, "{not-valid-json");
        using (var errDoc1 = JsonDocument.Parse(await ReceiveTextAsync(ws)))
        {
            Assert.Equal("error", errDoc1.RootElement.GetProperty("type").GetString());
            Assert.Equal("INVALID_JSON", errDoc1.RootElement.GetProperty("code").GetString());
        }

        // 2. Unknown resource ID -> validation error
        await SendTextAsync(ws, """{"action":"subscribe","resourceId":"4211-NOPE"}""");
        using (var errDoc2 = JsonDocument.Parse(await ReceiveTextAsync(ws)))
        {
            Assert.Equal("error", errDoc2.RootElement.GetProperty("type").GetString());
            Assert.Equal("RESOURCE_NOT_FOUND", errDoc2.RootElement.GetProperty("code").GetString());
        }

        // 3. Valid subscription to 4211-R1 on the SAME open connection -> ack
        await SendTextAsync(ws, """{"action":"subscribe","resourceId":"4211-R1"}""");
        using (var ackDoc = JsonDocument.Parse(await ReceiveTextAsync(ws)))
        {
            Assert.Equal("ack", ackDoc.RootElement.GetProperty("type").GetString());
            Assert.Equal("subscribe", ackDoc.RootElement.GetProperty("action").GetString());
            Assert.Equal("4211-R1", ackDoc.RootElement.GetProperty("resourceId").GetString());
            Assert.Equal(4231, ackDoc.RootElement.GetProperty("availableCapacity").GetInt32());
        }

        // 4. Create an order on 4211-R2 (unrelated resource) -> should NOT notify 4211-R1 subscriber
        var r2Resp = await _client.PostAsJsonAsync("/api/orders", new CreateOrderRequest
        {
            CustomerName = "Other Resource",
            ResourceId = "4211-R2",
            Quantity = 3
        });
        Assert.Equal(HttpStatusCode.Created, r2Resp.StatusCode);

        // 5. Create an order on 4211-R1 (qty 5 -> remaining 4226) -> Created event
        var createResp = await _client.PostAsJsonAsync("/api/orders", new CreateOrderRequest
        {
            CustomerName = "WS Customer",
            ResourceId = "4211-R1",
            Quantity = 5
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var createdOrder = await createResp.Content.ReadFromJsonAsync<OrderResponse>();

        using (var evtCreated = JsonDocument.Parse(await ReceiveTextAsync(ws)))
        {
            Assert.Equal("event", evtCreated.RootElement.GetProperty("type").GetString());
            Assert.Equal(createdOrder!.Id, evtCreated.RootElement.GetProperty("transactionId").GetString());
            Assert.Equal("4211-R1", evtCreated.RootElement.GetProperty("resourceId").GetString());
            Assert.Equal("Created", evtCreated.RootElement.GetProperty("eventType").GetString());
            Assert.Equal(4226, evtCreated.RootElement.GetProperty("remainingCapacity").GetInt32());
        }

        // 6. Failed business-rule PUT (qty 4230 -> 422) must NOT emit any WebSocket event
        var failPutResp = await _client.PutAsJsonAsync($"/api/orders/{createdOrder!.Id}", new UpdateOrderRequest
        {
            CustomerName = "WS Customer",
            ResourceId = "4211-R1",
            Quantity = 4230
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failPutResp.StatusCode);

        // 7. Valid PUT (qty 12 -> remaining 4219) -> Updated event
        var putResp = await _client.PutAsJsonAsync($"/api/orders/{createdOrder.Id}", new UpdateOrderRequest
        {
            CustomerName = "WS Customer",
            ResourceId = "4211-R1",
            Quantity = 12
        });
        Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);

        using (var evtUpdated = JsonDocument.Parse(await ReceiveTextAsync(ws)))
        {
            Assert.Equal(createdOrder.Id, evtUpdated.RootElement.GetProperty("transactionId").GetString());
            Assert.Equal("4211-R1", evtUpdated.RootElement.GetProperty("resourceId").GetString());
            Assert.Equal("Updated", evtUpdated.RootElement.GetProperty("eventType").GetString());
            Assert.Equal(4219, evtUpdated.RootElement.GetProperty("remainingCapacity").GetInt32());
        }

        // 8. DELETE -> Cancelled event (remaining restored to 4231)
        var delResp = await _client.DeleteAsync($"/api/orders/{createdOrder.Id}");
        Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);

        using (var evtCancelled = JsonDocument.Parse(await ReceiveTextAsync(ws)))
        {
            Assert.Equal(createdOrder.Id, evtCancelled.RootElement.GetProperty("transactionId").GetString());
            Assert.Equal("4211-R1", evtCancelled.RootElement.GetProperty("resourceId").GetString());
            Assert.Equal("Cancelled", evtCancelled.RootElement.GetProperty("eventType").GetString());
            Assert.Equal(4231, evtCancelled.RootElement.GetProperty("remainingCapacity").GetInt32());
        }

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Test complete", CancellationToken.None);
    }

    private async Task<(HttpStatusCode Status, string Body)> SendSoapRequestAsync(string resourceId)
    {
        var envelope = $"""
<?xml version="1.0" encoding="utf-8"?>
<soapenv:Envelope xmlns:soapenv="http://schemas.xmlsoap.org/soap/envelope/"
                  xmlns:tns="http://scm4211.retail.order/soap/v1">
  <soapenv:Header/>
  <soapenv:Body>
    <tns:GetResourceAvailability>
      <tns:resourceId>{System.Security.SecurityElement.Escape(resourceId)}</tns:resourceId>
    </tns:GetResourceAvailability>
  </soapenv:Body>
</soapenv:Envelope>
""";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/soap/availability")
        {
            Content = new StringContent(envelope, Encoding.UTF8, "text/xml")
        };
        request.Headers.Add("SOAPAction", "\"http://scm4211.retail.order/soap/v1/IOrderAvailabilitySoapService/GetResourceAvailability\"");

        using var response = await _soapClient.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body);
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
