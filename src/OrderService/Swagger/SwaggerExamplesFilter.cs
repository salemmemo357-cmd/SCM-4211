using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace OrderService.Swagger;

public sealed class SwaggerExamplesFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var method = context.ApiDescription.HttpMethod?.ToUpperInvariant();
        var path = context.ApiDescription.RelativePath?.ToLowerInvariant() ?? string.Empty;

        if (path == "api/orders" && method == "POST")
        {
            SetRequest(operation, OrderBody("Alice Smith", "4211-R1", 5));
            SetResponse(operation, "201", OrderResult("ORD-A1B2C3D4", "Alice Smith", "4211-R1", 5, "Confirmed", 4226, null));
            SetResponse(operation, "401", UnauthorizedExample());
            SetCommonErrorExamples(operation);
        }
        else if (path == "api/orders" && method == "GET")
        {
            SetResponse(operation, "200", new OpenApiArray
            {
                OrderResult("ORD-A1B2C3D4", "Alice Smith", "4211-R1", 5, "Confirmed", 4226, null)
            });
            SetResponse(operation, "401", UnauthorizedExample());
        }
        else if (path == "api/orders/{id}" && method == "GET")
        {
            SetResponse(operation, "200", OrderResult("ORD-A1B2C3D4", "Alice Smith", "4211-R1", 5, "Confirmed", 4226, null));
            SetResponse(operation, "401", UnauthorizedExample());
            SetResponse(operation, "404", ErrorExample(404, "ORDER_NOT_FOUND", "Order not found", "Order 'ORD-MISSING' was not found."));
        }
        else if (path == "api/orders/{id}" && method == "PUT")
        {
            SetRequest(operation, OrderBody("Alice Smith", "4211-R1", 12));
            SetResponse(operation, "200", OrderResult("ORD-A1B2C3D4", "Alice Smith", "4211-R1", 12, "Updated", 4219, "2026-12-09T18:05:00Z"));
            SetResponse(operation, "401", UnauthorizedExample());
            SetResponse(operation, "403", ForbiddenExample());
            SetCommonErrorExamples(operation);
        }
        else if (path == "api/orders/{id}" && method == "DELETE")
        {
            SetResponse(operation, "200", new OpenApiObject
            {
                ["id"] = new OpenApiString("ORD-A1B2C3D4"),
                ["status"] = new OpenApiString("Cancelled"),
                ["resourceId"] = new OpenApiString("4211-R1"),
                ["releasedQuantity"] = new OpenApiInteger(12),
                ["remainingResourceCapacity"] = new OpenApiInteger(4231),
                ["message"] = new OpenApiString("Released 12 unit(s) back to 4211-R1.")
            });
            SetResponse(operation, "401", UnauthorizedExample());
            SetResponse(operation, "403", ForbiddenExample());
            SetResponse(operation, "404", ErrorExample(404, "ORDER_NOT_FOUND", "Order not found", "Order 'ORD-MISSING' was not found."));
            SetResponse(operation, "409", ErrorExample(409, "CAPACITY_PRECONDITION_FAILED", "Capacity constraint failed", "Duplicate release rejected for 'ORD-A1B2C3D4'."));
            SetResponse(operation, "503", ErrorExample(503, "INVENTORY_SERVICE_UNAVAILABLE", "Inventory service unavailable", "Failed to release capacity in InventoryService."));
        }
        else if (path is "api/inventory" or "api/reset")
        {
            SetResponse(operation, "200", InventoryArrayExample());
            SetResponse(operation, "401", UnauthorizedExample());
        }
    }

    private static void SetCommonErrorExamples(OpenApiOperation operation)
    {
        SetResponse(operation, "400", ErrorExample(400, "VALIDATION_ERROR", "Invalid order request", "quantity must be greater than 0."));
        SetResponse(operation, "404", ErrorExample(404, "RESOURCE_NOT_FOUND", "Resource or reservation not found", "Resource '4211-R9' not found."));
        SetResponse(operation, "409", ErrorExample(409, "CAPACITY_PRECONDITION_FAILED", "Capacity constraint failed", "Insufficient capacity for '4211-R2'. Available: 4236, requested: 5000."));
        SetResponse(operation, "422", ErrorExample(422, "BUSINESS_RULE_VIOLATION", "Business rule violation", "Resource '4211-R1' must retain at least 2 units."));
        SetResponse(operation, "503", ErrorExample(503, "INVENTORY_SERVICE_UNAVAILABLE", "Inventory service unavailable", "InventoryService is unavailable."));
    }

    private static void SetRequest(OpenApiOperation op, IOpenApiAny example)
    {
        if (op.RequestBody?.Content.TryGetValue("application/json", out var media) == true)
        {
            media.Example = example;
        }
    }

    private static void SetResponse(OpenApiOperation op, string statusCode, IOpenApiAny example)
    {
        if (op.Responses.TryGetValue(statusCode, out var response) &&
            response.Content.TryGetValue("application/json", out var media))
        {
            media.Example = example;
        }
    }

    private static OpenApiObject OrderBody(string customerName, string resourceId, int quantity) => new()
    {
        ["customerName"] = new OpenApiString(customerName),
        ["resourceId"] = new OpenApiString(resourceId),
        ["quantity"] = new OpenApiInteger(quantity)
    };

    private static OpenApiObject OrderResult(
        string id, string customerName, string resourceId, int quantity, string status, int remaining, string? updatedAt) => new()
    {
        ["id"] = new OpenApiString(id),
        ["customerName"] = new OpenApiString(customerName),
        ["resourceId"] = new OpenApiString(resourceId),
        ["quantity"] = new OpenApiInteger(quantity),
        ["status"] = new OpenApiString(status),
        ["remainingResourceCapacity"] = new OpenApiInteger(remaining),
        ["createdAtUtc"] = new OpenApiString("2026-12-09T18:00:00Z"),
        ["updatedAtUtc"] = updatedAt is null ? new OpenApiNull() : new OpenApiString(updatedAt)
    };

    private static OpenApiObject UnauthorizedExample() =>
        ErrorExample(401, "UNAUTHORIZED", "Authentication required", "A valid signed JWT Bearer access token is required.");

    private static OpenApiObject ForbiddenExample() =>
        ErrorExample(403, "FORBIDDEN", "Insufficient permissions", "Administrator role ('Admin') is required for this operation.");

    private static OpenApiObject ErrorExample(int status, string code, string title, string detail) => new()
    {
        ["status"] = new OpenApiInteger(status),
        ["code"] = new OpenApiString(code),
        ["title"] = new OpenApiString(title),
        ["detail"] = new OpenApiString(detail),
        ["timestampUtc"] = new OpenApiString("2026-12-09T18:00:00Z")
    };

    private static OpenApiArray InventoryArrayExample() => new()
    {
        ResourceExample("4211-R1", 4231, 2),
        ResourceExample("4211-R2", 4236, 0),
        ResourceExample("4211-R3", 4241, 0)
    };

    private static OpenApiObject ResourceExample(string id, int capacity, int minRetained) => new()
    {
        ["resourceId"] = new OpenApiString(id),
        ["name"] = new OpenApiString($"Retail Item {id}"),
        ["initialCapacity"] = new OpenApiInteger(capacity),
        ["availableCapacity"] = new OpenApiInteger(capacity),
        ["reservedCapacity"] = new OpenApiInteger(0),
        ["minimumRetainedUnits"] = new OpenApiInteger(minRetained)
    };
}
