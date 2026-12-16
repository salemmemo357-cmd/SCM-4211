using System.Text.Json;
using Grpc.Core;
using InventoryService.Models;
using Scm4211.Contracts.Inventory;

namespace InventoryService.Services;

public sealed class InventoryStore
{
    private readonly object _gate = new();
    private readonly AssignmentConfig _config;
    private readonly Dictionary<string, InventoryResource> _resources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ActiveReservation> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _released = new(StringComparer.OrdinalIgnoreCase);

    public InventoryStore(IConfiguration configuration)
    {
        _config = LoadConfig(configuration);
        ResetInternal();
    }

    public GetAvailabilityResponse GetAvailability(string resourceId)
    {
        if (string.IsNullOrWhiteSpace(resourceId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "resource_id is required."));
        }

        lock (_gate)
        {
            if (!_resources.TryGetValue(resourceId.Trim(), out var resource))
            {
                throw new RpcException(new Status(StatusCode.NotFound, $"Resource '{resourceId}' not found."));
            }

            return ToProto(resource);
        }
    }

    public ListResourcesResponse ListResources()
    {
        lock (_gate)
        {
            var response = new ListResourcesResponse();
            foreach (var resource in _resources.Values.OrderBy(r => r.ResourceId, StringComparer.OrdinalIgnoreCase))
            {
                response.Resources.Add(ToProto(resource));
            }
            return response;
        }
    }

    public CapacityMutationResponse ReserveCapacity(string transactionId, string resourceId, int quantity)
    {
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "transaction_id is required."));
        }
        if (string.IsNullOrWhiteSpace(resourceId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "resource_id is required."));
        }
        if (quantity <= 0)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "quantity must be greater than 0."));
        }

        var txId = transactionId.Trim();
        var resId = resourceId.Trim();

        lock (_gate)
        {
            if (!_resources.TryGetValue(resId, out var resource))
            {
                throw new RpcException(new Status(StatusCode.NotFound, $"Resource '{resId}' not found."));
            }
            if (_active.ContainsKey(txId) || _released.Contains(txId))
            {
                throw new RpcException(new Status(StatusCode.AlreadyExists, $"Transaction '{txId}' already exists."));
            }

            EnsureCanReserve(resource, quantity);

            resource.AvailableCapacity -= quantity;
            _active[txId] = new ActiveReservation
            {
                TransactionId = txId,
                ResourceId = resource.ResourceId,
                Quantity = quantity,
                UpdatedAtUtc = DateTime.UtcNow
            };

            return ToMutationResponse(txId, resource, $"Reserved {quantity} unit(s) from {resource.ResourceId}.");
        }
    }

    public CapacityMutationResponse AdjustCapacity(string transactionId, string newResourceId, int newQuantity)
    {
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "transaction_id is required."));
        }
        if (string.IsNullOrWhiteSpace(newResourceId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "new_resource_id is required."));
        }
        if (newQuantity <= 0)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "new_quantity must be greater than 0."));
        }

        var txId = transactionId.Trim();
        var targetId = newResourceId.Trim();

        lock (_gate)
        {
            if (_released.Contains(txId))
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, $"Reservation '{txId}' was already released."));
            }
            if (!_active.TryGetValue(txId, out var existing))
            {
                throw new RpcException(new Status(StatusCode.NotFound, $"Active reservation '{txId}' not found."));
            }
            if (!_resources.TryGetValue(targetId, out var target))
            {
                throw new RpcException(new Status(StatusCode.NotFound, $"Resource '{targetId}' not found."));
            }

            var current = _resources[existing.ResourceId];

            if (string.Equals(existing.ResourceId, target.ResourceId, StringComparison.OrdinalIgnoreCase))
            {
                var delta = newQuantity - existing.Quantity;
                if (delta > 0)
                {
                    EnsureCanReserve(target, delta);
                }

                target.AvailableCapacity -= delta;
            }
            else
            {
                EnsureCanReserve(target, newQuantity);

                // Return old capacity and take new capacity atomically under the same lock.
                current.AvailableCapacity += existing.Quantity;
                target.AvailableCapacity -= newQuantity;
                existing.ResourceId = target.ResourceId;
            }

            existing.Quantity = newQuantity;
            existing.UpdatedAtUtc = DateTime.UtcNow;

            return ToMutationResponse(txId, target, $"Adjusted '{txId}' to {newQuantity} unit(s) of {target.ResourceId}.");
        }
    }

    public CapacityMutationResponse ReleaseCapacity(string transactionId)
    {
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "transaction_id is required."));
        }

        var txId = transactionId.Trim();

        lock (_gate)
        {
            if (_released.Contains(txId))
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, $"Duplicate release rejected for '{txId}'."));
            }
            if (!_active.TryGetValue(txId, out var existing))
            {
                throw new RpcException(new Status(StatusCode.NotFound, $"Active reservation '{txId}' not found."));
            }

            var resource = _resources[existing.ResourceId];
            resource.AvailableCapacity += existing.Quantity;
            _active.Remove(txId);
            _released.Add(txId);

            return ToMutationResponse(txId, resource, $"Released {existing.Quantity} unit(s) back to {resource.ResourceId}.");
        }
    }

    public ResetInventoryResponse Reset()
    {
        lock (_gate)
        {
            ResetInternal();
            var response = new ResetInventoryResponse
            {
                Success = true,
                Message = "Inventory reset to initial capacities."
            };

            foreach (var resource in _resources.Values.OrderBy(r => r.ResourceId, StringComparer.OrdinalIgnoreCase))
            {
                response.Resources.Add(ToProto(resource));
            }

            return response;
        }
    }

    private void EnsureCanReserve(InventoryResource resource, int amountNeeded)
    {
        if (resource.AvailableCapacity < amountNeeded)
        {
            throw new RpcException(new Status(
                StatusCode.FailedPrecondition,
                $"Insufficient capacity for '{resource.ResourceId}'. Available: {resource.AvailableCapacity}, requested: {amountNeeded}."));
        }

        var minRetained = string.Equals(resource.ResourceId, _config.BusinessRule.RestrictedResourceId, StringComparison.OrdinalIgnoreCase)
            ? _config.BusinessRule.MinimumRetainedUnits
            : 0;

        if (resource.AvailableCapacity - amountNeeded < minRetained)
        {
            throw new RpcException(new Status(
                StatusCode.FailedPrecondition,
                $"Resource '{resource.ResourceId}' must retain at least {minRetained} units. Available: {resource.AvailableCapacity}, requested: {amountNeeded}."));
        }
    }

    private void ResetInternal()
    {
        _resources.Clear();
        _active.Clear();
        _released.Clear();

        foreach (var seed in _config.InitialResources)
        {
            _resources[seed.ResourceId] = new InventoryResource
            {
                ResourceId = seed.ResourceId,
                Name = seed.Name,
                InitialCapacity = seed.InitialCapacity,
                AvailableCapacity = seed.InitialCapacity
            };
        }
    }

    private static GetAvailabilityResponse ToProto(InventoryResource r) => new()
    {
        ResourceId = r.ResourceId,
        Name = r.Name,
        InitialCapacity = r.InitialCapacity,
        AvailableCapacity = r.AvailableCapacity,
        ReservedCapacity = r.ReservedCapacity
    };

    private static CapacityMutationResponse ToMutationResponse(string txId, InventoryResource r, string message) => new()
    {
        Success = true,
        Message = message,
        TransactionId = txId,
        ResourceId = r.ResourceId,
        AvailableCapacity = r.AvailableCapacity,
        ReservedCapacity = r.ReservedCapacity
    };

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

                if (parsed?.InitialResources is { Count: > 0 })
                {
                    return parsed;
                }
            }
        }

        return new AssignmentConfig
        {
            BusinessRule = new BusinessRuleConfig
            {
                RestrictedResourceId = "4211-R1",
                MinimumRetainedUnits = 2
            },
            InitialResources =
            [
                new ResourceSeedConfig { ResourceId = "4211-R1", Name = "Retail Item 4211-R1", InitialCapacity = 4231 },
                new ResourceSeedConfig { ResourceId = "4211-R2", Name = "Retail Item 4211-R2", InitialCapacity = 4236 },
                new ResourceSeedConfig { ResourceId = "4211-R3", Name = "Retail Item 4211-R3", InitialCapacity = 4241 }
            ]
        };
    }
}
