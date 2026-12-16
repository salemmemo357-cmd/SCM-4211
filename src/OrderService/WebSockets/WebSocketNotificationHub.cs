using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Grpc.Core;
using Scm4211.Contracts.Inventory;

namespace OrderService.WebSockets;

public sealed class WebSocketSubscriptionRequest
{
    public string? Action { get; set; }
    public string? ResourceId { get; set; }
}

public sealed class WebSocketNotificationHub
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed class ClientConnection
    {
        public required string Id { get; init; }
        public required WebSocket Socket { get; init; }
        // WebSocket.SendAsync allows only one concurrent send per socket.
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public HashSet<string> Subscriptions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public object SubLock { get; } = new();
    }

    private readonly ConcurrentDictionary<string, ClientConnection> _clients = new();
    private readonly InventoryGrpc.InventoryGrpcClient _inventory;
    private readonly ILogger<WebSocketNotificationHub> _logger;

    public WebSocketNotificationHub(InventoryGrpc.InventoryGrpcClient inventory, ILogger<WebSocketNotificationHub> logger)
    {
        _inventory = inventory;
        _logger = logger;
    }

    public async Task HandleConnectionAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "Expected a WebSocket request at /ws/notifications." });
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var client = new ClientConnection { Id = Guid.NewGuid().ToString("N")[..8], Socket = socket };
        _clients[client.Id] = client;
        _logger.LogInformation("WebSocket client {Id} connected.", client.Id);

        var buffer = new byte[4096];
        try
        {
            while (socket.State == WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), context.RequestAborted);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        if (socket.State == WebSocketState.CloseReceived)
                        {
                            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None);
                        }
                        return;
                    }
                    if (result.Count > 0)
                    {
                        ms.Write(buffer, 0, result.Count);
                    }
                }
                while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text)
                {
                    await SendErrorAsync(client, "UNSUPPORTED_MESSAGE_TYPE", null, "Only UTF-8 JSON text messages are supported.", context.RequestAborted);
                    continue;
                }

                await ProcessMessageAsync(client, Encoding.UTF8.GetString(ms.ToArray()), context.RequestAborted);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException ex)
        {
            _logger.LogDebug(ex, "WebSocket client {Id} disconnected.", client.Id);
        }
        finally
        {
            _clients.TryRemove(client.Id, out _);
            client.SendLock.Dispose();
            _logger.LogInformation("WebSocket client {Id} disconnected.", client.Id);
        }
    }

    public async Task NotifyResourceChangedAsync(
        string transactionId,
        string resourceId,
        string eventType,
        int remainingCapacity,
        int? quantity = null)
    {
        var payload = new
        {
            type = "event",
            transactionId,
            resourceId,
            eventType,
            remainingCapacity,
            quantity,
            timestampUtc = DateTime.UtcNow
        };

        foreach (var client in _clients.Values)
        {
            if (client.Socket.State != WebSocketState.Open)
            {
                continue;
            }

            bool isSubscribed;
            lock (client.SubLock)
            {
                isSubscribed = client.Subscriptions.Contains(resourceId);
            }

            if (!isSubscribed)
            {
                continue;
            }

            try
            {
                // Use CancellationToken.None so a client disconnect does not abort notifications to other subscribers.
                await SendJsonAsync(client, payload, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to notify WebSocket client {Id}.", client.Id);
            }
        }
    }

    private async Task ProcessMessageAsync(ClientConnection client, string rawJson, CancellationToken ct)
    {
        WebSocketSubscriptionRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<WebSocketSubscriptionRequest>(rawJson, JsonOptions);
        }
        catch (JsonException)
        {
            await SendErrorAsync(client, "INVALID_JSON", null, "Payload must be valid JSON.", ct);
            return;
        }

        if (request is null)
        {
            await SendErrorAsync(client, "INVALID_JSON", null, "Payload cannot be null.", ct);
            return;
        }

        var action = request.Action?.Trim().ToLowerInvariant();
        if (action is not ("subscribe" or "unsubscribe"))
        {
            await SendErrorAsync(client, "INVALID_ACTION", request.ResourceId, "action must be 'subscribe' or 'unsubscribe'.", ct);
            return;
        }

        if (string.IsNullOrWhiteSpace(request.ResourceId))
        {
            await SendErrorAsync(client, "INVALID_RESOURCE_ID", null, "resourceId is required.", ct);
            return;
        }

        var resourceId = request.ResourceId.Trim();

        if (action == "unsubscribe")
        {
            bool removed;
            lock (client.SubLock)
            {
                removed = client.Subscriptions.Remove(resourceId);
            }

            await SendJsonAsync(client, new
            {
                type = "ack",
                action = "unsubscribe",
                resourceId,
                message = removed ? $"Unsubscribed from '{resourceId}'." : $"Not subscribed to '{resourceId}'.",
                timestampUtc = DateTime.UtcNow
            }, ct);
            return;
        }

        GetAvailabilityResponse availability;
        try
        {
            availability = await _inventory.GetAvailabilityAsync(
                new GetAvailabilityRequest { ResourceId = resourceId },
                cancellationToken: ct);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
            await SendErrorAsync(client, "RESOURCE_NOT_FOUND", resourceId, $"Resource '{resourceId}' not found.", ct);
            return;
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.InvalidArgument)
        {
            await SendErrorAsync(client, "INVALID_RESOURCE_ID", resourceId, ex.Status.Detail, ct);
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Inventory gRPC unavailable during WebSocket subscribe to {ResourceId}", resourceId);
            await SendErrorAsync(client, "INVENTORY_SERVICE_UNAVAILABLE", resourceId, "InventoryService is unavailable.", ct);
            return;
        }

        lock (client.SubLock)
        {
            client.Subscriptions.Add(availability.ResourceId);
        }

        await SendJsonAsync(client, new
        {
            type = "ack",
            action = "subscribe",
            resourceId = availability.ResourceId,
            availableCapacity = availability.AvailableCapacity,
            message = $"Subscribed to '{availability.ResourceId}'.",
            timestampUtc = DateTime.UtcNow
        }, ct);
    }

    private static Task SendErrorAsync(ClientConnection client, string code, string? resourceId, string message, CancellationToken ct) =>
        SendJsonAsync(client, new
        {
            type = "error",
            code,
            resourceId,
            message,
            timestampUtc = DateTime.UtcNow
        }, ct);

    private static async Task SendJsonAsync(ClientConnection client, object payload, CancellationToken ct)
    {
        if (client.Socket.State != WebSocketState.Open)
        {
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOptions));
        await client.SendLock.WaitAsync(ct);
        try
        {
            if (client.Socket.State == WebSocketState.Open)
            {
                await client.Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
            }
        }
        finally
        {
            client.SendLock.Release();
        }
    }
}
