using System.Text.Json;
using Grpc.Core;
using OrderService.Models;
using OrderService.WebSockets;
using Scm4211.Contracts.Inventory;

namespace OrderService.Services;

public sealed class OrderManager
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, OrderResponse> _orders = new(StringComparer.OrdinalIgnoreCase);
    private readonly InventoryGrpc.InventoryGrpcClient _inventory;
    private readonly WebSocketNotificationHub _hub;
    private readonly ILogger<OrderManager> _logger;

    public OrderManager(
        InventoryGrpc.InventoryGrpcClient inventory,
        WebSocketNotificationHub hub,
        IConfiguration configuration,
        ILogger<OrderManager> logger)
    {
        _inventory = inventory;
        _hub = hub;
        _logger = logger;
        Config = LoadConfig(configuration);
    }

    public AssignmentConfig Config { get; }

    public async Task<(int Status, object Body)> CreateOrderAsync(CreateOrderRequest request, CancellationToken ct)
    {
        var validationError = ValidateFields(request.CustomerName, request.ResourceId, request.Quantity);
        if (validationError is not null)
        {
            return Fail(400, "VALIDATION_ERROR", "Invalid order request", validationError);
        }

        var customerName = request.CustomerName.Trim();
        var resourceId = request.ResourceId.Trim();
        var orderId = $"ORD-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";

        await _gate.WaitAsync(ct);
        try
        {
            // Check the R1 retention rule before reserving so violations return 422 instead of 409.
            if (IsRestricted(resourceId))
            {
                var (avail, availErr) = await CallGrpcAsync(
                    () => _inventory.GetAvailabilityAsync(new GetAvailabilityRequest { ResourceId = resourceId }, cancellationToken: ct).ResponseAsync,
                    "GetAvailability",
                    "Failed to read availability from InventoryService.");

                if (availErr is not null)
                {
                    return (availErr.Status, availErr);
                }

                var minRetained = Config.BusinessRule.MinimumRetainedUnits;
                if (request.Quantity > avail!.AvailableCapacity - minRetained)
                {
                    var maxAllowed = Math.Max(0, avail.AvailableCapacity - minRetained);
                    return Fail(
                        422,
                        "BUSINESS_RULE_VIOLATION",
                        "Business rule violation",
                        $"Resource '{avail.ResourceId}' must retain at least {minRetained} units. Available: {avail.AvailableCapacity}, requested: {request.Quantity}, max allowed: {maxAllowed}.");
                }
            }

            var (grpc, err) = await CallGrpcAsync(
                () => _inventory.ReserveCapacityAsync(
                    new ReserveCapacityRequest
                    {
                        TransactionId = orderId,
                        ResourceId = resourceId,
                        Quantity = request.Quantity
                    },
                    cancellationToken: ct).ResponseAsync,
                "ReserveCapacity",
                "Failed to reserve capacity in InventoryService. Transaction was not created.");

            if (err is not null)
            {
                return (err.Status, err);
            }

            if (!grpc!.Success)
            {
                return Fail(409, "RESERVATION_REJECTED", "Capacity reservation rejected", grpc.Message);
            }

            var order = new OrderResponse
            {
                Id = orderId,
                CustomerName = customerName,
                ResourceId = grpc.ResourceId,
                Quantity = request.Quantity,
                Status = "Confirmed",
                RemainingResourceCapacity = grpc.AvailableCapacity,
                CreatedAtUtc = DateTime.UtcNow
            };

            _orders[orderId] = order;
            await _hub.NotifyResourceChangedAsync(orderId, order.ResourceId, "Created", grpc.AvailableCapacity, order.Quantity);
            return (201, order);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(int Status, object Body)> GetOrderByIdAsync(string id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return Fail(400, "INVALID_ORDER_ID", "Invalid order ID", "Order ID is required.");
        }

        await _gate.WaitAsync(ct);
        try
        {
            return _orders.TryGetValue(id.Trim(), out var order)
                ? (200, order)
                : Fail(404, "ORDER_NOT_FOUND", "Order not found", $"Order '{id}' was not found.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<OrderResponse>> ListOrdersAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return _orders.Values.OrderBy(o => o.CreatedAtUtc).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(int Status, object Body)> UpdateOrderAsync(string id, UpdateOrderRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return Fail(400, "INVALID_ORDER_ID", "Invalid order ID", "Order ID is required.");
        }

        var validationError = ValidateFields(request.CustomerName, request.ResourceId, request.Quantity);
        if (validationError is not null)
        {
            return Fail(400, "VALIDATION_ERROR", "Invalid order request", validationError);
        }

        var orderId = id.Trim();
        var customerName = request.CustomerName.Trim();
        var targetResourceId = request.ResourceId.Trim();

        await _gate.WaitAsync(ct);
        try
        {
            if (!_orders.TryGetValue(orderId, out var existing))
            {
                return Fail(404, "ORDER_NOT_FOUND", "Order not found", $"Order '{orderId}' was not found.");
            }

            if (IsRestricted(targetResourceId))
            {
                var (avail, availErr) = await CallGrpcAsync(
                    () => _inventory.GetAvailabilityAsync(new GetAvailabilityRequest { ResourceId = targetResourceId }, cancellationToken: ct).ResponseAsync,
                    "GetAvailability",
                    "Failed to read availability from InventoryService.");

                if (availErr is not null)
                {
                    return (availErr.Status, availErr);
                }

                var effectiveRemaining = string.Equals(existing.ResourceId, targetResourceId, StringComparison.OrdinalIgnoreCase)
                    ? (long)avail!.AvailableCapacity + existing.Quantity - request.Quantity
                    : (long)avail!.AvailableCapacity - request.Quantity;

                var minRetained = Config.BusinessRule.MinimumRetainedUnits;
                if (effectiveRemaining < minRetained)
                {
                    return Fail(
                        422,
                        "BUSINESS_RULE_VIOLATION",
                        "Business rule violation",
                        $"Resource '{avail.ResourceId}' must retain at least {minRetained} units. Updating '{orderId}' to {request.Quantity} would leave {effectiveRemaining}.");
                }
            }

            var (grpc, err) = await CallGrpcAsync(
                () => _inventory.AdjustCapacityAsync(
                    new AdjustCapacityRequest
                    {
                        TransactionId = orderId,
                        NewResourceId = targetResourceId,
                        NewQuantity = request.Quantity
                    },
                    cancellationToken: ct).ResponseAsync,
                "AdjustCapacity",
                "Failed to adjust capacity in InventoryService. Order state was left unchanged.");

            if (err is not null)
            {
                return (err.Status, err);
            }

            if (!grpc!.Success)
            {
                return Fail(409, "ADJUSTMENT_REJECTED", "Capacity adjustment rejected", grpc.Message);
            }

            var updated = existing with
            {
                CustomerName = customerName,
                ResourceId = grpc.ResourceId,
                Quantity = request.Quantity,
                Status = "Updated",
                RemainingResourceCapacity = grpc.AvailableCapacity,
                UpdatedAtUtc = DateTime.UtcNow
            };

            _orders[orderId] = updated;

            await _hub.NotifyResourceChangedAsync(orderId, updated.ResourceId, "Updated", grpc.AvailableCapacity, updated.Quantity);

            if (!string.Equals(existing.ResourceId, updated.ResourceId, StringComparison.OrdinalIgnoreCase))
            {
                var (prevAvail, prevErr) = await CallGrpcAsync(
                    () => _inventory.GetAvailabilityAsync(new GetAvailabilityRequest { ResourceId = existing.ResourceId }, cancellationToken: ct).ResponseAsync,
                    "GetAvailability",
                    "Failed to read previous resource availability.");

                if (prevErr is null && prevAvail is not null)
                {
                    await _hub.NotifyResourceChangedAsync(orderId, existing.ResourceId, "Updated", prevAvail.AvailableCapacity, 0);
                }
            }

            return (200, updated);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(int Status, object Body)> DeleteOrderAsync(string id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return Fail(400, "INVALID_ORDER_ID", "Invalid order ID", "Order ID is required.");
        }

        var orderId = id.Trim();

        await _gate.WaitAsync(ct);
        try
        {
            if (!_orders.TryGetValue(orderId, out var existing))
            {
                return Fail(404, "ORDER_NOT_FOUND", "Order not found", $"Order '{orderId}' was not found.");
            }

            var (grpc, err) = await CallGrpcAsync(
                () => _inventory.ReleaseCapacityAsync(new ReleaseCapacityRequest { TransactionId = orderId }, cancellationToken: ct).ResponseAsync,
                "ReleaseCapacity",
                "Failed to release capacity in InventoryService. Order was not deleted.");

            if (err is not null)
            {
                return (err.Status, err);
            }

            if (!grpc!.Success)
            {
                return Fail(409, "RELEASE_REJECTED", "Capacity release rejected", grpc.Message);
            }

            _orders.Remove(orderId);
            await _hub.NotifyResourceChangedAsync(orderId, grpc.ResourceId, "Cancelled", grpc.AvailableCapacity, existing.Quantity);

            return (200, new DeleteOrderResponse
            {
                Id = orderId,
                Status = "Cancelled",
                ResourceId = grpc.ResourceId,
                ReleasedQuantity = existing.Quantity,
                RemainingResourceCapacity = grpc.AvailableCapacity,
                Message = grpc.Message
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(int Status, object Body)> GetInventoryAsync(CancellationToken ct)
    {
        var (grpc, err) = await CallGrpcAsync(
            () => _inventory.ListResourcesAsync(new ListResourcesRequest(), cancellationToken: ct).ResponseAsync,
            "ListResources",
            "Failed to query InventoryService.");

        return err is not null
            ? (err.Status, err)
            : (200, grpc!.Resources.Select(ToResourceResponse).ToList());
    }

    public async Task<(int Status, object Body)> ResetAllAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var (grpc, err) = await CallGrpcAsync(
                () => _inventory.ResetInventoryAsync(new ResetInventoryRequest(), cancellationToken: ct).ResponseAsync,
                "ResetInventory",
                "Failed to reset InventoryService.");

            if (err is not null)
            {
                return (err.Status, err);
            }

            _orders.Clear();
            return (200, grpc!.Resources.Select(ToResourceResponse).ToList());
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(T? Result, ApiErrorResponse? Error)> CallGrpcAsync<T>(
        Func<Task<T>> call,
        string operation,
        string unavailableMessage)
    {
        try
        {
            return (await call(), null);
        }
        catch (RpcException ex)
        {
            _logger.LogWarning(ex, "gRPC {Operation} failed ({StatusCode}): {Detail}", operation, ex.StatusCode, ex.Status.Detail);
            var (status, code, title, detail) = ex.StatusCode switch
            {
                StatusCode.InvalidArgument => (400, "INVALID_ARGUMENT", "Invalid gRPC request", ex.Status.Detail),
                StatusCode.NotFound => (404, "RESOURCE_NOT_FOUND", "Resource or reservation not found", ex.Status.Detail),
                StatusCode.AlreadyExists => (409, "DUPLICATE_TRANSACTION", "Duplicate transaction", ex.Status.Detail),
                StatusCode.FailedPrecondition => (409, "CAPACITY_PRECONDITION_FAILED", "Capacity constraint failed", ex.Status.Detail),
                _ => (503, "INVENTORY_GRPC_ERROR", "Inventory gRPC service failed", $"InventoryService error ({ex.StatusCode}): {ex.Status.Detail}")
            };

            return (default, new ApiErrorResponse { Status = status, Code = code, Title = title, Detail = detail });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected failure calling InventoryService {Operation}", operation);
            return (default, new ApiErrorResponse
            {
                Status = 503,
                Code = "INVENTORY_SERVICE_UNAVAILABLE",
                Title = "Inventory service unavailable",
                Detail = unavailableMessage
            });
        }
    }

    private ResourceAvailabilityResponse ToResourceResponse(GetAvailabilityResponse r) => new()
    {
        ResourceId = r.ResourceId,
        Name = r.Name,
        InitialCapacity = r.InitialCapacity,
        AvailableCapacity = r.AvailableCapacity,
        ReservedCapacity = r.ReservedCapacity,
        MinimumRetainedUnits = IsRestricted(r.ResourceId) ? Config.BusinessRule.MinimumRetainedUnits : 0
    };

    private bool IsRestricted(string resourceId) =>
        string.Equals(resourceId.Trim(), Config.BusinessRule.RestrictedResourceId, StringComparison.OrdinalIgnoreCase);

    private static string? ValidateFields(string? customerName, string? resourceId, int quantity)
    {
        if (string.IsNullOrWhiteSpace(customerName) || customerName.Trim().Length < 2)
        {
            return "customerName must be at least 2 non-whitespace characters.";
        }
        if (string.IsNullOrWhiteSpace(resourceId))
        {
            return "resourceId is required.";
        }
        if (quantity <= 0)
        {
            return "quantity must be greater than 0.";
        }
        return null;
    }

    private static (int Status, object Body) Fail(int status, string code, string title, string detail) =>
        (status, new ApiErrorResponse { Status = status, Code = code, Title = title, Detail = detail });

    private static AssignmentConfig LoadConfig(IConfiguration configuration)
    {
        var paths = new[]
        {
            configuration["AssignmentConfigPath"],
            Path.Combine(AppContext.BaseDirectory, "assignment-config.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "assignment-config.json"),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "assignment-config.json"))
        };

        foreach (var path in paths)
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                var parsed = JsonSerializer.Deserialize<AssignmentConfig>(
                    File.ReadAllText(path),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                if (parsed is not null)
                {
                    return parsed;
                }
            }
        }

        return new AssignmentConfig();
    }
}
