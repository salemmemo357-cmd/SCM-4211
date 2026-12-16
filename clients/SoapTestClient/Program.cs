using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

var baseUrl = args.Length > 0 && !args[0].StartsWith("--") ? args[0].TrimEnd('/') : "http://localhost:5001";
var soapUrl = $"{baseUrl}/soap/availability";
const string soapAction = "\"http://scm4211.retail.order/soap/v1/IOrderAvailabilitySoapService/GetResourceAvailability\"";

var jwtToken = ResolveToken(args);
using var http = new HttpClient();
using var restHttp = new HttpClient();
if (!string.IsNullOrWhiteSpace(jwtToken))
{
    restHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwtToken);
}

Console.WriteLine($"=== Task 3 SOAP 1.1 Client ({soapUrl}) ===");

// 1. Verify WSDL contract is exposed (internal SOAP endpoint requires no JWT)
var wsdlResp = await http.GetAsync($"{soapUrl}?wsdl");
Console.WriteLine($"1. WSDL GET status: {(int)wsdlResp.StatusCode} {wsdlResp.StatusCode}");
var wsdlXml = await wsdlResp.Content.ReadAsStringAsync();
Console.WriteLine($"   WSDL length: {wsdlXml.Length} bytes");

// 2. Reset initial data and create a REST transaction on 4211-R1 (qty 7) using JWT
await restHttp.PostAsync($"{baseUrl}/api/reset", null);
var createResp = await restHttp.PostAsJsonAsync($"{baseUrl}/api/orders", new
{
    customerName = "SOAP Demo Customer",
    resourceId = "4211-R1",
    quantity = 7
});
createResp.EnsureSuccessStatusCode();
var createdJson = await createResp.Content.ReadAsStringAsync();
using var createdDoc = JsonDocument.Parse(createdJson);
var txId = createdDoc.RootElement.GetProperty("id").GetString();
Console.WriteLine($"2. Created REST order: id={txId}, resourceId=4211-R1, quantity=7");

// 3. Call SOAP GetResourceAvailability for 4211-R1 (reflecting the REST transaction)
Console.WriteLine("\n3. Sending valid SOAP 1.1 request for resourceId=4211-R1...");
var validEnvelope = BuildSoapEnvelope("4211-R1");
var (validStatus, validBody) = await SendSoapAsync(http, soapUrl, soapAction, validEnvelope);
Console.WriteLine($"   HTTP Status: {validStatus}");
Console.WriteLine(FormatXml(validBody));

// 4. Call SOAP GetResourceAvailability with invalid resourceId -> SOAP Fault
Console.WriteLine("\n4. Sending invalid SOAP 1.1 request for resourceId=4211-INVALID...");
var invalidEnvelope = BuildSoapEnvelope("4211-INVALID");
var (faultStatus, faultBody) = await SendSoapAsync(http, soapUrl, soapAction, invalidEnvelope);
Console.WriteLine($"   HTTP Status: {faultStatus}");
Console.WriteLine(FormatXml(faultBody));

// Cleanup REST test order (requires Admin JWT)
var delResp = await restHttp.DeleteAsync($"{baseUrl}/api/orders/{txId}");
Console.WriteLine($"5. Cleanup REST DELETE status: {(int)delResp.StatusCode} {delResp.StatusCode}");

static string BuildSoapEnvelope(string resourceId) => $"""
<?xml version="1.0" encoding="utf-8"?>
<soapenv:Envelope xmlns:soapenv="http://schemas.xmlsoap.org/soap/envelope/"
                  xmlns:tns="http://scm4211.retail.order/soap/v1">
  <soapenv:Header/>
  <soapenv:Body>
    <tns:GetResourceAvailability>
      <tns:resourceId>{System.Security.SecurityElement.Escape(resourceId)}</tns:resourceId>
    </tns:GetResourceAvailability>
  </soapenv:Body>
</soapenv:Envelope>
""";

static async Task<(int Status, string Body)> SendSoapAsync(
    HttpClient client, string url, string action, string envelope)
{
    using var request = new HttpRequestMessage(HttpMethod.Post, url)
    {
        Content = new StringContent(envelope, Encoding.UTF8, "text/xml")
    };
    request.Headers.Add("SOAPAction", action);

    using var response = await client.SendAsync(request);
    var body = await response.Content.ReadAsStringAsync();
    return ((int)response.StatusCode, body);
}

static string FormatXml(string xml)
{
    try
    {
        return XDocument.Parse(xml).ToString();
    }
    catch
    {
        return xml;
    }
}

static string? ResolveToken(string[] args)
{
    for (var i = 0; i < args.Length - 1; i++)
    {
        if (args[i].Equals("--token", StringComparison.OrdinalIgnoreCase))
        {
            return args[i + 1];
        }
    }

    var envToken = Environment.GetEnvironmentVariable("JWT_TOKEN");
    if (!string.IsNullOrWhiteSpace(envToken))
    {
        return envToken;
    }

    var signingKey = Environment.GetEnvironmentVariable("JWT_SIGNING_KEY")
        ?? Environment.GetEnvironmentVariable("Jwt__SigningKey");
    if (string.IsNullOrWhiteSpace(signingKey))
    {
        Console.Error.WriteLine("Note: Supply --token, JWT_TOKEN, or JWT_SIGNING_KEY for authenticated REST setup/cleanup.");
        return null;
    }

    var now = DateTimeOffset.UtcNow;
    var header = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"alg":"HS256","typ":"JWT"}""")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
    {
        sub = "soap-demo-admin",
        role = "Admin",
        iss = Environment.GetEnvironmentVariable("Jwt__Issuer") ?? "scm-4211-auth",
        aud = Environment.GetEnvironmentVariable("Jwt__Audience") ?? "scm-4211-api",
        iat = now.ToUnixTimeSeconds(),
        exp = now.AddMinutes(15).ToUnixTimeSeconds()
    }))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    var input = $"{header}.{payload}";
    using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(signingKey));
    var sig = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(input))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    return $"{input}.{sig}";
}
