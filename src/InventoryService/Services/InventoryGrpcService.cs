using Grpc.Core;
using Scm4211.Contracts.Inventory;

namespace InventoryService.Services;

public sealed class InventoryGrpcService : InventoryGrpc.InventoryGrpcBase
{
    private readonly InventoryStore _store;
    private readonly ILogger<InventoryGrpcService> _logger;

    public InventoryGrpcService(InventoryStore store, ILogger<InventoryGrpcService> logger)
    {
        _store = store;
        _logger = logger;
    }

    public override Task<GetAvailabilityResponse> GetAvailability(GetAvailabilityRequest request, ServerCallContext context)
    {
        return Task.FromResult(_store.GetAvailability(request.ResourceId));
    }

    public override Task<ListResourcesResponse> ListResources(ListResourcesRequest request, ServerCallContext context)
    {
        return Task.FromResult(_store.ListResources());
    }

    public override Task<CapacityMutationResponse> ReserveCapacity(ReserveCapacityRequest request, ServerCallContext context)
    {
        var result = _store.ReserveCapacity(request.TransactionId, request.ResourceId, request.Quantity);
        _logger.LogInformation("Reserved {Quantity} of {ResourceId} for tx {TransactionId}. Remaining={Available}",
            request.Quantity, result.ResourceId, result.TransactionId, result.AvailableCapacity);
        return Task.FromResult(result);
    }

    public override Task<CapacityMutationResponse> AdjustCapacity(AdjustCapacityRequest request, ServerCallContext context)
    {
        var result = _store.AdjustCapacity(request.TransactionId, request.NewResourceId, request.NewQuantity);
        _logger.LogInformation("Adjusted tx {TransactionId} to {Quantity} of {ResourceId}. Remaining={Available}",
            result.TransactionId, request.NewQuantity, result.ResourceId, result.AvailableCapacity);
        return Task.FromResult(result);
    }

    public override Task<CapacityMutationResponse> ReleaseCapacity(ReleaseCapacityRequest request, ServerCallContext context)
    {
        var result = _store.ReleaseCapacity(request.TransactionId);
        _logger.LogInformation("Released tx {TransactionId} on {ResourceId}. Remaining={Available}",
            result.TransactionId, result.ResourceId, result.AvailableCapacity);
        return Task.FromResult(result);
    }

    public override Task<ResetInventoryResponse> ResetInventory(ResetInventoryRequest request, ServerCallContext context)
    {
        var result = _store.Reset();
        _logger.LogInformation("Inventory store reset to initial capacities.");
        return Task.FromResult(result);
    }
}
