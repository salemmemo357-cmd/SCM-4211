extern alias InventorySvc;
extern alias OrderSvc;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OrderSvc::Scm4211.Contracts.Inventory;

namespace Scm4211.Tests;

internal static class TestJwtHelper
{
    public const string RuntimeTestSigningKey = "TestOnlyRuntimeSigningKey_SCM4211_32BytesMinimum!";
    public const string Issuer = "scm-4211-auth";
    public const string Audience = "scm-4211-api";

    public static WebApplicationFactory<OrderSvc::Program> CreateOrderServiceFactory(
        HttpMessageHandler inventoryHandler,
        Uri inventoryBaseAddress)
    {
        return new WebApplicationFactory<OrderSvc::Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Jwt:SigningKey"] = RuntimeTestSigningKey,
                        ["Jwt:Issuer"] = Issuer,
                        ["Jwt:Audience"] = Audience
                    });
                });

                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<InventoryGrpc.InventoryGrpcClient>();
                    services.AddGrpcClient<InventoryGrpc.InventoryGrpcClient>(options =>
                    {
                        options.Address = inventoryBaseAddress;
                    })
                    .ConfigurePrimaryHttpMessageHandler(() => inventoryHandler);
                });
            });
    }

    public static string CreateAdminToken() => CreateToken(role: "Admin", subject: "admin-test");

    public static string CreateUserToken() => CreateToken(role: "User", subject: "user-test");

    public static string CreateToken(
        string role = "User",
        string subject = "user-test",
        string issuer = Issuer,
        string audience = Audience,
        int expiresMinutes = 60,
        string signingKey = RuntimeTestSigningKey)
    {
        var now = DateTimeOffset.UtcNow;
        var headerJson = JsonSerializer.Serialize(new { alg = "HS256", typ = "JWT" });
        var payloadJson = JsonSerializer.Serialize(new
        {
            sub = subject,
            role,
            iss = issuer,
            aud = audience,
            iat = now.AddMinutes(-2).ToUnixTimeSeconds(),
            nbf = now.AddMinutes(-2).ToUnixTimeSeconds(),
            exp = now.AddMinutes(expiresMinutes).ToUnixTimeSeconds()
        });

        var encodedHeader = Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));
        var encodedPayload = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
        var signingInput = $"{encodedHeader}.{encodedPayload}";

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(signingKey));
        var signature = Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput)));
        return $"{signingInput}.{signature}";
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
