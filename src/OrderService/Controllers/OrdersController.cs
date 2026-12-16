using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OrderService.Models;
using OrderService.Security;
using OrderService.Services;

namespace OrderService.Controllers;

/// <summary>
/// REST API for managing Retail Orders (Service A) backed by InventoryService (Service B) over gRPC.
/// </summary>
[Authorize]
[ApiController]
[Route("api/orders")]
[Produces("application/json")]
public sealed class OrdersController : ControllerBase
{
    private readonly OrderManager _orders;

    public OrdersController(OrderManager orders)
    {
        _orders = orders;
    }

    /// <summary>
    /// Creates a new order and reserves inventory capacity via Service B (gRPC).
    /// </summary>
    /// <remarks>
    /// Enforces the assignment business rule: Resource 4211-R1 must retain at least 2 units.
    /// </remarks>
    [HttpPost]
    [ProducesResponseType(typeof(OrderResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> CreateOrder([FromBody] CreateOrderRequest request, CancellationToken ct)
    {
        var (status, body) = await _orders.CreateOrderAsync(request, ct);
        return status == 201
            ? CreatedAtAction(nameof(GetOrderById), new { id = ((OrderResponse)body).Id }, body)
            : StatusCode(status, body);
    }

    /// <summary>
    /// Lists all active orders.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<OrderResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> ListOrders(CancellationToken ct)
    {
        return Ok(await _orders.ListOrdersAsync(ct));
    }

    /// <summary>
    /// Retrieves an order by its transaction ID.
    /// </summary>
    [HttpGet("{id}")]
    [ProducesResponseType(typeof(OrderResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOrderById([FromRoute] string id, CancellationToken ct)
    {
        var (status, body) = await _orders.GetOrderByIdAsync(id, ct);
        return StatusCode(status, body);
    }

    /// <summary>
    /// Updates an existing order and adjusts inventory capacity atomically via Service B (gRPC).
    /// Requires an Admin JWT role.
    /// </summary>
    /// <remarks>
    /// Enforces the assignment business rule on update: Resource 4211-R1 must retain at least 2 units.
    /// </remarks>
    [HttpPut("{id}")]
    [Authorize(Roles = JwtAuthExtensions.AdminRole)]
    [ProducesResponseType(typeof(OrderResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> UpdateOrder([FromRoute] string id, [FromBody] UpdateOrderRequest request, CancellationToken ct)
    {
        var (status, body) = await _orders.UpdateOrderAsync(id, request, ct);
        return StatusCode(status, body);
    }

    /// <summary>
    /// Cancels an order and releases its reserved capacity back to Service B (gRPC).
    /// Requires an Admin JWT role.
    /// </summary>
    [HttpDelete("{id}")]
    [Authorize(Roles = JwtAuthExtensions.AdminRole)]
    [ProducesResponseType(typeof(DeleteOrderResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> DeleteOrder([FromRoute] string id, CancellationToken ct)
    {
        var (status, body) = await _orders.DeleteOrderAsync(id, ct);
        return StatusCode(status, body);
    }
}
