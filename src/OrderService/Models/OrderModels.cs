using System.ComponentModel.DataAnnotations;

namespace OrderService.Models;

public sealed class AssignmentConfig
{
    public string StudentId { get; set; } = "2124210";
    public int AssignmentNumber { get; set; } = 4211;
    public string Namespace { get; set; } = "scm-4211";
    public string Project { get; set; } = "Retail: Order / Inventory";
    public BusinessRuleConfig BusinessRule { get; set; } = new();
    public List<ResourceSeedConfig> InitialResources { get; set; } = new();
}

public sealed class BusinessRuleConfig
{
    public string Description { get; set; } = "Resource 1 must retain at least 2 units.";
    public string RestrictedResourceId { get; set; } = "4211-R1";
    public int MinimumRetainedUnits { get; set; } = 2;
}

public sealed class ResourceSeedConfig
{
    public string ResourceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int InitialCapacity { get; set; }
}

public sealed class CreateOrderRequest
{
    /// <summary>Customer name placing the order.</summary>
    [Required(ErrorMessage = "customerName is required.")]
    [StringLength(100, MinimumLength = 2, ErrorMessage = "customerName must be between 2 and 100 characters.")]
    public string CustomerName { get; set; } = string.Empty;

    /// <summary>Target inventory resource ID (e.g. 4211-R1, 4211-R2, 4211-R3).</summary>
    [Required(ErrorMessage = "resourceId is required.")]
    public string ResourceId { get; set; } = string.Empty;

    /// <summary>Number of units to reserve (must be greater than 0).</summary>
    [Range(1, int.MaxValue, ErrorMessage = "quantity must be greater than 0.")]
    public int Quantity { get; set; }
}

public sealed class UpdateOrderRequest
{
    /// <summary>Updated customer name.</summary>
    [Required(ErrorMessage = "customerName is required.")]
    [StringLength(100, MinimumLength = 2, ErrorMessage = "customerName must be between 2 and 100 characters.")]
    public string CustomerName { get; set; } = string.Empty;

    /// <summary>Updated target inventory resource ID.</summary>
    [Required(ErrorMessage = "resourceId is required.")]
    public string ResourceId { get; set; } = string.Empty;

    /// <summary>Updated number of units to reserve (must be greater than 0).</summary>
    [Range(1, int.MaxValue, ErrorMessage = "quantity must be greater than 0.")]
    public int Quantity { get; set; }
}

public sealed record OrderResponse
{
    public required string Id { get; init; }
    public required string CustomerName { get; init; }
    public required string ResourceId { get; init; }
    public required int Quantity { get; init; }
    public required string Status { get; init; }
    public required int RemainingResourceCapacity { get; init; }
    public required DateTime CreatedAtUtc { get; init; }
    public DateTime? UpdatedAtUtc { get; init; }
}

public sealed class DeleteOrderResponse
{
    public required string Id { get; init; }
    public required string Status { get; init; }
    public required string ResourceId { get; init; }
    public required int ReleasedQuantity { get; init; }
    public required int RemainingResourceCapacity { get; init; }
    public required string Message { get; init; }
}

public sealed class ResourceAvailabilityResponse
{
    public required string ResourceId { get; init; }
    public required string Name { get; init; }
    public required int InitialCapacity { get; init; }
    public required int AvailableCapacity { get; init; }
    public required int ReservedCapacity { get; init; }
    public required int MinimumRetainedUnits { get; init; }
}

public sealed class ApiErrorResponse
{
    public required int Status { get; init; }
    public required string Code { get; init; }
    public required string Title { get; init; }
    public required string Detail { get; init; }
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
}
