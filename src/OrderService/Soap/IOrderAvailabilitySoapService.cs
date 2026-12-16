using System.Runtime.Serialization;
using CoreWCF;

namespace OrderService.Soap;

[ServiceContract(Namespace = "http://scm4211.retail.order/soap/v1")]
public interface IOrderAvailabilitySoapService
{
    [OperationContract(Name = "GetResourceAvailability")]
    Task<ResourceAvailabilitySoapDto> GetResourceAvailabilityAsync(string resourceId);
}

[DataContract(Namespace = "http://scm4211.retail.order/soap/v1")]
public sealed class ResourceAvailabilitySoapDto
{
    [DataMember(Order = 1)]
    public string ResourceId { get; set; } = string.Empty;

    [DataMember(Order = 2)]
    public string Name { get; set; } = string.Empty;

    [DataMember(Order = 3)]
    public int InitialCapacity { get; set; }

    [DataMember(Order = 4)]
    public int AvailableCapacity { get; set; }

    [DataMember(Order = 5)]
    public int ReservedCapacity { get; set; }

    [DataMember(Order = 6)]
    public int MinimumRetainedUnits { get; set; }

    [DataMember(Order = 7)]
    public DateTime CheckedAtUtc { get; set; }
}
