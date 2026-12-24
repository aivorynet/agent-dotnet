// Run: dotnet run --project tests/Reliability   (exit code 0 = all checks pass)
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using AIVory.Monitor;
using AIVory.Monitor.Capture;
using AIVory.Monitor.Transport;

var failed = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}");
    if (!ok) failed++;
}

var probe = new TcpListener(IPAddress.Loopback, 0);
probe.Start();
var port = ((IPEndPoint)probe.LocalEndpoint).Port;
probe.Stop();

var connection = new BackendConnection(new AgentConfig { ApiKey = "key", BackendUrl = $"ws://localhost:{port}/" });
_ = connection.ConnectAsync();
var context = new Dictionary<string, object?> { ["password"] = "hunter2" };
connection.SendException(new ExceptionData { Message = "outage token=hunter2", RequestContext = context });

var watch = Stopwatch.StartNew();
Check("flush with a dead backend returns false in time",
    !connection.Flush(TimeSpan.FromMilliseconds(500)) && watch.Elapsed < TimeSpan.FromSeconds(2));
Check("data of the program does not change", (string?)context["password"] == "hunter2");

var server = new HttpListener();
server.Prefixes.Add($"http://localhost:{port}/");
server.Start();
using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var http = await server.GetContextAsync().WaitAsync(limit.Token);
var socket = (await http.AcceptWebSocketAsync(null)).WebSocket;
var buffer = new byte[65536];
async Task<string> Receive()
{
    var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), limit.Token);
    return Encoding.UTF8.GetString(buffer, 0, result.Count);
}

await Receive(); // register
await socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes("{\"type\":\"registered\",\"payload\":{}}")), WebSocketMessageType.Text, true, limit.Token);
var sent = await Receive();

Check("error during the outage arrives later", sent.Contains("\"message\":\"outage"));
Check("secrets are removed", sent.Contains("[hidden]") && !sent.Contains("hunter2"));

var capture = new ExceptionCapture(new AgentConfig { ApiKey = "key" }, connection);
static Exception Thrown() { try { throw new InvalidOperationException("again"); } catch (InvalidOperationException e) { return e; } }
var first = Thrown();
capture.Capture(first);
capture.Capture(first);
capture.Capture(Thrown());
var events = new[] { await Receive(), await Receive() };
Check("an error that comes back is reported again", events.All(e => e.Contains("again")));
var more = Receive();
Check("one exception object is reported once", await Task.WhenAny(more, Task.Delay(500)) != more);

await connection.DisconnectAsync();
server.Stop();
return failed == 0 ? 0 : 1;
