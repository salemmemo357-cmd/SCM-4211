using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var role = GetArg(args, "--role") ?? "User";
var sub = GetArg(args, "--sub") ?? (role.Equals("Admin", StringComparison.OrdinalIgnoreCase) ? "admin-4211" : "user-4211");
var issuer = GetArg(args, "--issuer") ?? Environment.GetEnvironmentVariable("Jwt__Issuer") ?? "scm-4211-auth";
var audience = GetArg(args, "--audience") ?? Environment.GetEnvironmentVariable("Jwt__Audience") ?? "scm-4211-api";
var expiresMinutes = int.TryParse(GetArg(args, "--expires-minutes"), out var mins) ? mins : 60;
var rawOnly = args.Contains("--raw", StringComparer.OrdinalIgnoreCase);

var signingKey = GetArg(args, "--key")
    ?? Environment.GetEnvironmentVariable("JWT_SIGNING_KEY")
    ?? Environment.GetEnvironmentVariable("Jwt__SigningKey");

if (string.IsNullOrWhiteSpace(signingKey) || Encoding.UTF8.GetByteCount(signingKey) < 32)
{
    Console.Error.WriteLine("ERROR: Provide a signing key >= 32 bytes via --key, JWT_SIGNING_KEY, or Jwt__SigningKey.");
    Environment.Exit(1);
    return;
}

var now = DateTimeOffset.UtcNow;
var exp = now.AddMinutes(expiresMinutes);

var headerJson = JsonSerializer.Serialize(new { alg = "HS256", typ = "JWT" });
var payloadJson = JsonSerializer.Serialize(new
{
    sub,
    role,
    iss = issuer,
    aud = audience,
    iat = now.ToUnixTimeSeconds(),
    nbf = now.AddMinutes(-1).ToUnixTimeSeconds(),
    exp = exp.ToUnixTimeSeconds()
});

var encodedHeader = Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));
var encodedPayload = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
var signingInput = $"{encodedHeader}.{encodedPayload}";

using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(signingKey));
var signatureBytes = hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput));
var token = $"{signingInput}.{Base64UrlEncode(signatureBytes)}";

if (rawOnly)
{
    Console.WriteLine(token);
}
else
{
    Console.WriteLine($"sub={sub} role={role} iss={issuer} aud={audience} exp={exp:O}");
    Console.WriteLine(token);
}

static string? GetArg(string[] args, string name)
{
    for (var i = 0; i < args.Length - 1; i++)
    {
        if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            return args[i + 1];
        }
    }
    return null;
}

static string Base64UrlEncode(byte[] bytes) =>
    Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
