using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var baseHttpUrl = args.Length > 0 && !args[0].StartsWith("--")
    ? args[0].TrimEnd('/')
    : "http://localhost:5001";
var listenOnly = args.Contains("--listen", StringComparer.OrdinalIgnoreCase);
var resourceToWatch = "4211-R1";
string? tokenArg = null;
for (var i = 0; i < args.Length - 1; i++)
{
    if (args[i].Equals("--resource", StringComparison.OrdinalIgnoreCase))
    {
        resourceToWatch = args[i + 1];
    }
    else if (args[i].Equals("--token", StringComparison.OrdinalIgnoreCase))
    {
        tokenArg = args[i + 1];
    }
}

var jwtToken = tokenArg ?? ResolveToken();
var wsUri = new Uri(baseHttpUrl.Replace("https://", "wss://").Replace("http://", "ws://") + "/ws/notifications");

Console.WriteLine($"=== Task 4 WebSocket Console Client ({wsUri}) ===");

using var ws = new ClientWebSocket();
if (!string.IsNullOrWhiteSpace(jwtToken))
{
    ws.Options.SetRequestHeader("Authorization", $"Bearer {jwtToken}");
}
await ws.ConnectAsync(wsUri, CancellationToken.None);
Console.WriteLine("Connected on persistent WebSocket connection (JWT authenticated).");

using var receiveCts = new CancellationTokenSource();
var eventsReceived = new List<string>();
var ackTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
var errTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
var eventWaiters = new Queue<TaskCompletionSource<string>>();

var receiveTask = Task.Run(async () =>
{
    var buffer = new byte[4096];
    try
    {
        while (ws.State == WebSocketState.Open && !receiveCts.IsCancellationRequested)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), receiveCts.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }
                if (result.Count > 0)
                {
                    ms.Write(buffer, 0, result.Count);
                }
            }
            while (!result.EndOfMessage);

            var msg = Encoding.UTF8.GetString(ms.ToArray());
            Console.WriteLine($"[WS RECEIVED] {msg}");

            using var doc = JsonDocument.Parse(msg);
            var msgType = doc.RootElement.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
            if (msgType == "error")
            {
                errTcs.TrySetResult(msg);
            }
            else if (msgType == "ack")
            {
                ackTcs.TrySetResult(msg);
            }
            else if (msgType == "event")
            {
                eventsReceived.Add(msg);
                lock (eventWaiters)
                {
                    if (eventWaiters.Count > 0)
                    {
                        eventWaiters.Dequeue().TrySetResult(msg);
                    }
                }
            }
        }
    }
    catch (OperationCanceledException)
    {
    }
});

// 1. Send invalid subscription first to demonstrate validation error
Console.WriteLine("\n1. Sending invalid subscription (resourceId=4211-INVALID)...");
await SendTextAsync(ws, """{"action":"subscribe","resourceId":"4211-INVALID"}""");
await errTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

// 2. Send valid subscription on the SAME open WebSocket connection
Console.WriteLine($"\n2. Sending valid subscription (resourceId={resourceToWatch}) on the same connection...");
await SendTextAsync(ws, JsonSerializer.Serialize(new { action = "subscribe", resourceId = resourceToWatch }));
await ackTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

if (listenOnly)
{
    Console.WriteLine($"\nListening on {resourceToWatch}. Press ENTER to exit...");
    Console.ReadLine();
}
else
{
    using var http = new HttpClient();
    if (!string.IsNullOrWhiteSpace(jwtToken))
    {
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwtToken);
    }
    await http.PostAsync($"{baseHttpUrl}/api/reset", null);

    // Prepare 3 event waiters on the SAME open WebSocket connection (Created, Updated, Cancelled)
    var w1 = EnqueueEventWaiter(eventWaiters);
    var w2 = EnqueueEventWaiter(eventWaiters);
    var w3 = EnqueueEventWaiter(eventWaiters);

    Console.WriteLine("\n3. Triggering REST POST (Created), PUT (Updated), and DELETE (Cancelled)...");
    var createResp = await http.PostAsJsonAsync($"{baseHttpUrl}/api/orders", new
    {
        customerName = "WebSocket Demo",
        resourceId = resourceToWatch,
        quantity = 10
    });
    createResp.EnsureSuccessStatusCode();
    var createdDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
    var orderId = createdDoc.RootElement.GetProperty("id").GetString()!;
    await w1.Task.WaitAsync(TimeSpan.FromSeconds(5));

    var putResp = await http.PutAsJsonAsync($"{baseHttpUrl}/api/orders/{orderId}", new
    {
        customerName = "WebSocket Demo",
        resourceId = resourceToWatch,
        quantity = 25
    });
    putResp.EnsureSuccessStatusCode();
    await w2.Task.WaitAsync(TimeSpan.FromSeconds(5));

    var delResp = await http.DeleteAsync($"{baseHttpUrl}/api/orders/{orderId}");
    delResp.EnsureSuccessStatusCode();
    await w3.Task.WaitAsync(TimeSpan.FromSeconds(5));

    Console.WriteLine($"\nReceived all {eventsReceived.Count} lifecycle events on the same persistent WebSocket connection.");
}

receiveCts.Cancel();
if (ws.State == WebSocketState.Open)
{
    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
}
await receiveTask;

static async Task SendTextAsync(ClientWebSocket socket, string json)
{
    var bytes = Encoding.UTF8.GetBytes(json);
    await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
}

static TaskCompletionSource<string> EnqueueEventWaiter(Queue<TaskCompletionSource<string>> waiters)
{
    var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    lock (waiters)
    {
        waiters.Enqueue(tcs);
    }
    return tcs;
}

static string? ResolveToken()
{
    var envToken = Environment.GetEnvironmentVariable("JWT_TOKEN");
    if (!string.IsNullOrWhiteSpace(envToken))
    {
        return envToken;
    }

    var signingKey = Environment.GetEnvironmentVariable("JWT_SIGNING_KEY")
        ?? Environment.GetEnvironmentVariable("Jwt__SigningKey");
    if (string.IsNullOrWhiteSpace(signingKey))
    {
        Console.Error.WriteLine("Note: Supply --token, JWT_TOKEN, or JWT_SIGNING_KEY to authenticate with JWT.");
        return null;
    }

    var now = DateTimeOffset.UtcNow;
    var header = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"alg":"HS256","typ":"JWT"}""")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
    {
        sub = "ws-demo-admin",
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
