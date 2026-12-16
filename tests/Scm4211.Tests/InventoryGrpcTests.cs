extern alias InventorySvc;
extern alias OrderSvc;

using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Mvc.Testing;
using OrderSvc::Scm4211.Contracts.Inventory;

namespace Scm4211.Tests;

public sealed class InventoryGrpcTests : IAsyncLifetime
{
    private WebApplicationFactory<InventorySvc::Program> _factory = null!;
    private GrpcChannel _channel = null!;
    private InventoryGrpc.InventoryGrpcClient _client = null!;

    public Task InitializeAsync()
    {
        _factory = new WebApplicationFactory<InventorySvc::Program>();
        var httpClient = _factory.CreateDefaultClient();
        _channel = GrpcChannel.ForAddress(httpClient.BaseAddress!, new GrpcChannelOptions
        {
            HttpClient = httpClient
        });
        _client = new InventoryGrpc.InventoryGrpcClient(_channel);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _channel.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task SeedData_MatchesStudentId2124210_Assignment4211()
    {
        var list = await _client.ListResourcesAsync(new ListResourcesRequest());

        Assert.Equal(3, list.Resources.Count);
        Assert.Equal("4211-R1", list.Resources[0].ResourceId);
        Assert.Equal(4231, list.Resources[0].InitialCapacity);
        Assert.Equal(4231, list.Resources[0].AvailableCapacity);
        Assert.Equal(0, list.Resources[0].ReservedCapacity);

        Assert.Equal("4211-R2", list.Resources[1].ResourceId);
        Assert.Equal(4236, list.Resources[1].InitialCapacity);
        Assert.Equal(4236, list.Resources[1].AvailableCapacity);

        Assert.Equal("4211-R3", list.Resources[2].ResourceId);
        Assert.Equal(4241, list.Resources[2].InitialCapacity);
        Assert.Equal(4241, list.Resources[2].AvailableCapacity);
    }

    [Fact]
    public async Task ReserveAdjustRelease_WorkflowAndDuplicateReleaseRejection_WorksAndPreservesState()
    {
        await _client.ResetInventoryAsync(new ResetInventoryRequest());

        // Reserve 10 on 4211-R2 (4236 -> 4226)
        var reserve = await _client.ReserveCapacityAsync(new ReserveCapacityRequest
        {
            TransactionId = "TX-100",
            ResourceId = "4211-R2",
            Quantity = 10
        });
        Assert.True(reserve.Success);
        Assert.Equal(4226, reserve.AvailableCapacity);
        Assert.Equal(10, reserve.ReservedCapacity);

        // Adjust same resource to 25 (4226 -> 4211)
        var adjustSame = await _client.AdjustCapacityAsync(new AdjustCapacityRequest
        {
            TransactionId = "TX-100",
            NewResourceId = "4211-R2",
            NewQuantity = 25
        });
        Assert.True(adjustSame.Success);
        Assert.Equal(4211, adjustSame.AvailableCapacity);
        Assert.Equal(25, adjustSame.ReservedCapacity);

        // Adjust to different resource 4211-R3 qty 15 -> R2 restored to 4236, R3 becomes 4226
        var adjustCross = await _client.AdjustCapacityAsync(new AdjustCapacityRequest
        {
            TransactionId = "TX-100",
            NewResourceId = "4211-R3",
            NewQuantity = 15
        });
        Assert.True(adjustCross.Success);
        Assert.Equal("4211-R3", adjustCross.ResourceId);
        Assert.Equal(4226, adjustCross.AvailableCapacity);

        var r2 = await _client.GetAvailabilityAsync(new GetAvailabilityRequest { ResourceId = "4211-R2" });
        Assert.Equal(4236, r2.AvailableCapacity);

        // Release TX-100 -> R3 restored to 4241
        var release = await _client.ReleaseCapacityAsync(new ReleaseCapacityRequest { TransactionId = "TX-100" });
        Assert.True(release.Success);
        Assert.Equal(4241, release.AvailableCapacity);

        // Duplicate release MUST be rejected and leave state unchanged
        var dupEx = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.ReleaseCapacityAsync(new ReleaseCapacityRequest { TransactionId = "TX-100" }));
        Assert.Equal(StatusCode.FailedPrecondition, dupEx.StatusCode);

        var r3AfterDup = await _client.GetAvailabilityAsync(new GetAvailabilityRequest { ResourceId = "4211-R3" });
        Assert.Equal(4241, r3AfterDup.AvailableCapacity);
    }

    [Fact]
    public async Task InvalidAndInsufficientCapacityRequests_AreRejectedAndLeaveStateUnchanged()
    {
        await _client.ResetInventoryAsync(new ResetInventoryRequest());

        var badQty = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.ReserveCapacityAsync(new ReserveCapacityRequest
            {
                TransactionId = "TX-BAD-QTY",
                ResourceId = "4211-R1",
                Quantity = 0
            }));
        Assert.Equal(StatusCode.InvalidArgument, badQty.StatusCode);

        var missingRes = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.ReserveCapacityAsync(new ReserveCapacityRequest
            {
                TransactionId = "TX-MISSING",
                ResourceId = "4211-R99",
                Quantity = 1
            }));
        Assert.Equal(StatusCode.NotFound, missingRes.StatusCode);

        var tooMuch = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.ReserveCapacityAsync(new ReserveCapacityRequest
            {
                TransactionId = "TX-OVER",
                ResourceId = "4211-R2",
                Quantity = 4237
            }));
        Assert.Equal(StatusCode.FailedPrecondition, tooMuch.StatusCode);

        // Verify failed cross-resource adjust leaves BOTH resources unchanged
        await _client.ReserveCapacityAsync(new ReserveCapacityRequest
        {
            TransactionId = "TX-KEEP",
            ResourceId = "4211-R2",
            Quantity = 100
        });

        var badCrossAdjust = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.AdjustCapacityAsync(new AdjustCapacityRequest
            {
                TransactionId = "TX-KEEP",
                NewResourceId = "4211-R3",
                NewQuantity = 5000
            }));
        Assert.Equal(StatusCode.FailedPrecondition, badCrossAdjust.StatusCode);

        var r2 = await _client.GetAvailabilityAsync(new GetAvailabilityRequest { ResourceId = "4211-R2" });
        var r3 = await _client.GetAvailabilityAsync(new GetAvailabilityRequest { ResourceId = "4211-R3" });
        Assert.Equal(4136, r2.AvailableCapacity);
        Assert.Equal(4241, r3.AvailableCapacity);
    }

    [Fact]
    public async Task Resource1MinimumRetainedUnits_IsEnforcedDirectlyInGrpcService()
    {
        await _client.ResetInventoryAsync(new ResetInventoryRequest());

        var reserveRuleViolation = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.ReserveCapacityAsync(new ReserveCapacityRequest
            {
                TransactionId = "TX-R1-OVER",
                ResourceId = "4211-R1",
                Quantity = 4230
            }));
        Assert.Equal(StatusCode.FailedPrecondition, reserveRuleViolation.StatusCode);

        var r1AfterFail = await _client.GetAvailabilityAsync(new GetAvailabilityRequest { ResourceId = "4211-R1" });
        Assert.Equal(4231, r1AfterFail.AvailableCapacity);

        var okReserve = await _client.ReserveCapacityAsync(new ReserveCapacityRequest
        {
            TransactionId = "TX-R1-OK",
            ResourceId = "4211-R1",
            Quantity = 4229
        });
        Assert.Equal(2, okReserve.AvailableCapacity);

        var adjustRuleViolation = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.AdjustCapacityAsync(new AdjustCapacityRequest
            {
                TransactionId = "TX-R1-OK",
                NewResourceId = "4211-R1",
                NewQuantity = 4230
            }));
        Assert.Equal(StatusCode.FailedPrecondition, adjustRuleViolation.StatusCode);

        var r1AfterAdjustFail = await _client.GetAvailabilityAsync(new GetAvailabilityRequest { ResourceId = "4211-R1" });
        Assert.Equal(2, r1AfterAdjustFail.AvailableCapacity);
    }
}
