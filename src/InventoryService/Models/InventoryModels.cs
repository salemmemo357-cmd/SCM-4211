namespace InventoryService.Models;

public sealed class AssignmentConfig
{
    public string StudentId { get; set; } = string.Empty;
    public int AssignmentNumber { get; set; }
    public string Namespace { get; set; } = string.Empty;
    public string Project { get; set; } = string.Empty;
    public BusinessRuleConfig BusinessRule { get; set; } = new();
    public List<ResourceSeedConfig> InitialResources { get; set; } = new();
}

public sealed class BusinessRuleConfig
{
    public string Description { get; set; } = string.Empty;
    public string RestrictedResourceId { get; set; } = string.Empty;
    public int MinimumRetainedUnits { get; set; }
}

public sealed class ResourceSeedConfig
{
    public string ResourceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int InitialCapacity { get; set; }
}

public sealed class InventoryResource
{
    public required string ResourceId { get; init; }
    public required string Name { get; init; }
    public required int InitialCapacity { get; init; }
    public int AvailableCapacity { get; set; }
    public int ReservedCapacity => InitialCapacity - AvailableCapacity;
}

public sealed class ActiveReservation
{
    public required string TransactionId { get; init; }
    public required string ResourceId { get; set; }
    public required int Quantity { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
