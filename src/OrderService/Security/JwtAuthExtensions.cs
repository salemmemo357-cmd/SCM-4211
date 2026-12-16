using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using OrderService.Models;

namespace OrderService.Security;

/// <summary>
/// Configures signed JWT Bearer authentication and role-based authorization for REST and WebSocket endpoints.
/// </summary>
public static class JwtAuthExtensions
{
    public const string DefaultIssuer = "scm-4211-auth";
    public const string DefaultAudience = "scm-4211-api";
    public const string AdminRole = "Admin";
    public const string UserRole = "User";

    public static IServiceCollection AddJwtSecurity(this IServiceCollection services)
    {
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer();

        // Defer reading IConfiguration until the host configuration (including test overrides and env vars) is built.
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IConfiguration>((options, configuration) =>
            {
                var signingKey = configuration["Jwt:SigningKey"] ?? configuration["JWT_SIGNING_KEY"];
                if (string.IsNullOrWhiteSpace(signingKey) || Encoding.UTF8.GetByteCount(signingKey) < 32)
                {
                    throw new InvalidOperationException(
                        "JWT signing key is missing or shorter than 32 bytes. " +
                        "Supply 'Jwt__SigningKey' or 'JWT_SIGNING_KEY' at runtime (kept out of Git).");
                }

                var issuer = string.IsNullOrWhiteSpace(configuration["Jwt:Issuer"])
                    ? DefaultIssuer
                    : configuration["Jwt:Issuer"]!.Trim();

                var audience = string.IsNullOrWhiteSpace(configuration["Jwt:Audience"])
                    ? DefaultAudience
                    : configuration["Jwt:Audience"]!.Trim();

                var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey));

                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = securityKey,
                    ValidateIssuer = true,
                    ValidIssuer = issuer,
                    ValidateAudience = true,
                    ValidAudience = audience,
                    ValidateLifetime = true,
                    RequireExpirationTime = true,
                    ClockSkew = TimeSpan.Zero,
                    NameClaimType = "sub",
                    RoleClaimType = "role"
                };

                options.Events = new JwtBearerEvents
                {
                    OnAuthenticationFailed = context =>
                    {
                        var logger = context.HttpContext.RequestServices
                            .GetRequiredService<ILoggerFactory>()
                            .CreateLogger("OrderService.JwtAuth");
                        logger.LogWarning(context.Exception, "JWT authentication failed.");
                        return Task.CompletedTask;
                    },
                    OnMessageReceived = context =>
                    {
                        // Allow browser/query-string WebSocket clients to supply ?access_token=... in addition to Authorization header.
                        if (string.IsNullOrEmpty(context.Token) &&
                            context.HttpContext.Request.Path.StartsWithSegments("/ws/notifications") &&
                            context.Request.Query.TryGetValue("access_token", out var accessToken) &&
                            !string.IsNullOrWhiteSpace(accessToken))
                        {
                            context.Token = accessToken.ToString();
                        }

                        return Task.CompletedTask;
                    },
                    OnChallenge = async context =>
                    {
                        context.HandleResponse();
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        context.Response.ContentType = "application/json";

                        var detail = !string.IsNullOrWhiteSpace(context.ErrorDescription)
                            ? context.ErrorDescription
                            : "A valid signed JWT Bearer access token is required.";

                        await context.Response.WriteAsJsonAsync(new ApiErrorResponse
                        {
                            Status = StatusCodes.Status401Unauthorized,
                            Code = "UNAUTHORIZED",
                            Title = "Authentication required",
                            Detail = detail
                        });
                    },
                    OnForbidden = async context =>
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        context.Response.ContentType = "application/json";

                        await context.Response.WriteAsJsonAsync(new ApiErrorResponse
                        {
                            Status = StatusCodes.Status403Forbidden,
                            Code = "FORBIDDEN",
                            Title = "Insufficient permissions",
                            Detail = "Administrator role ('Admin') is required for this operation."
                        });
                    }
                };
            });

        services.AddAuthorization();
        return services;
    }
}
