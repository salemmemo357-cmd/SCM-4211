using CoreWCF;
using Grpc.Core;
using OrderService.Services;
using Scm4211.Contracts.Inventory;

namespace OrderService.Soap;

public sealed class OrderAvailabilitySoapService : IOrderAvailabilitySoapService
{
    private const string SoapEnvelopeNs = "http://schemas.xmlsoap.org/soap/envelope/";
    private readonly InventoryGrpc.InventoryGrpcClient _inventory;
    private readonly OrderManager _orders;
    private readonly ILogger<OrderAvailabilitySoapService> _logger;

    public OrderAvailabilitySoapService(
        InventoryGrpc.InventoryGrpcClient inventory,
        OrderManager orders,
        ILogger<OrderAvailabilitySoapService> logger)
    {
        _inventory = inventory;
        _orders = orders;
        _logger = logger;
    }

    public async Task<ResourceAvailabilitySoapDto> GetResourceAvailabilityAsync(string resourceId)
    {
        if (string.IsNullOrWhiteSpace(resourceId))
        {
            throw new FaultException("resourceId is required.", new FaultCode("Client", SoapEnvelopeNs));
        }

        var trimmedId = resourceId.Trim();

        try
        {
            var grpc = await _inventory.GetAvailabilityAsync(new GetAvailabilityRequest { ResourceId = trimmedId });
            var isRestricted = string.Equals(
                grpc.ResourceId,
                _orders.Config.BusinessRule.RestrictedResourceId,
                StringComparison.OrdinalIgnoreCase);

            return new ResourceAvailabilitySoapDto
            {
                ResourceId = grpc.ResourceId,
                Name = grpc.Name,
                InitialCapacity = grpc.InitialCapacity,
                AvailableCapacity = grpc.AvailableCapacity,
                ReservedCapacity = grpc.ReservedCapacity,
                MinimumRetainedUnits = isRestricted ? _orders.Config.BusinessRule.MinimumRetainedUnits : 0,
                CheckedAtUtc = DateTime.UtcNow
            };
        }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.NotFound or StatusCode.InvalidArgument)
        {
            _logger.LogWarning("SOAP availability rejected for {ResourceId}: {Detail}", trimmedId, ex.Status.Detail);
            throw new FaultException($"Invalid resource ID '{trimmedId}': {ex.Status.Detail}", new FaultCode("Client", SoapEnvelopeNs));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SOAP availability failed for {ResourceId}", trimmedId);
            throw new FaultException("Inventory service is unavailable.", new FaultCode("Server", SoapEnvelopeNs));
        }
    }
}
