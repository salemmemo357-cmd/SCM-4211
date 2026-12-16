using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OrderService.Models;
using OrderService.Services;

namespace OrderService.Controllers;

/// <summary>
/// Endpoints for reading inventory availability from Service B and resetting initial seed data.
/// </summary>
[Authorize]
[ApiController]
[Route("api")]
[Produces("application/json")]
public sealed class InventoryProxyController : ControllerBase
{
    private readonly OrderManager _orders;

    public InventoryProxyController(OrderManager orders)
    {
        _orders = orders;
    }

    /// <summary>
    /// Reads current inventory availability for all resources from Service B via gRPC.
    /// </summary>
    [HttpGet("inventory")]
    [ProducesResponseType(typeof(IReadOnlyList<ResourceAvailabilityResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> GetInventory(CancellationToken ct)
    {
        var (status, body) = await _orders.GetInventoryAsync(ct);
        return StatusCode(status, body);
    }

    /// <summary>
    /// Resets all orders in Service A and restores initial inventory capacities in Service B via gRPC.
    /// </summary>
    [HttpPost("reset")]
    [ProducesResponseType(typeof(IReadOnlyList<ResourceAvailabilityResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Reset(CancellationToken ct)
    {
        var (status, body) = await _orders.ResetAllAsync(ct);
        return StatusCode(status, body);
    }

    /// <summary>
    /// Returns the loaded assignment configuration for Student ID 2124210 (N = 4211).
    /// </summary>
    [HttpGet("config")]
    [ProducesResponseType(typeof(AssignmentConfig), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public IActionResult GetConfig() => Ok(_orders.Config);
}
