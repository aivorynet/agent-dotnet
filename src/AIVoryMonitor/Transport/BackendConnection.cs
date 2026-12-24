using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace AIVory.Monitor.Transport;

/// <summary>
/// Manages WebSocket connection to the AIVory backend.
/// </summary>
public class BackendConnection : IDisposable
{
    private readonly AgentConfig _config;
    private readonly ILogger? _logger;
    private const int MaxPending = 100;

    // Set inside the connection loop, so the agent does not capture its own connection errors.
    internal static readonly AsyncLocal<bool> InAgent = new();

    // Messages that wait for the connection, oldest first. Guarded by itself.
    private readonly Queue<string> _pending = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private ClientWebSocket? _webSocket;
    private CancellationTokenSource? _cts;

    private int _reconnectAttempts = 0;
    private volatile bool _isConnected = false;
    private volatile bool _registered = false;
    private volatile bool _stopped = false;
    private bool _isDisposed = false;
    private volatile bool _authFailed = false;
    private string? _agentId;

    public event Action<JsonElement>? OnMessage;
    public event Action<string>? OnBreakpointSet;
    public event Action<string>? OnBreakpointRemove;

    public bool IsConnected => _isConnected && _webSocket?.State == WebSocketState.Open;
    public string? AgentId => _agentId;

    public BackendConnection(AgentConfig config, ILogger? logger = null)
    {
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// Connects to the backend WebSocket server and keeps the connection up.
    /// The task completes when the first connection is open, or when the agent stops.
    /// </summary>
    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (_isDisposed) throw new ObjectDisposedException(nameof(BackendConnection));

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _stopped = false;
        var token = _cts.Token;
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(() => RunAsync(connected, token));
        return connected.Task;
    }

    private async Task RunAsync(TaskCompletionSource connected, CancellationToken cancellationToken)
    {
        InAgent.Value = true;

        // No limit: an agent that gives up during an outage stays silent until the next restart.
        while (!cancellationToken.IsCancellationRequested && !_authFailed)
        {
            using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                _webSocket = new ClientWebSocket();
                _webSocket.Options.SetRequestHeader("X-Agent-Key", _config.ApiKey);

                Log($"Connecting to {_config.BackendUrl}...");
                await _webSocket.ConnectAsync(new Uri(_config.BackendUrl), cancellationToken);

                _isConnected = true;
                Log("Connected to backend");

                await RegisterAsync();
                connected.TrySetResult();

                var send = SendLoopAsync(session.Token);
                var heartbeat = HeartbeatLoopAsync(session.Token);
                await ReceiveLoopAsync(session.Token);
                session.Cancel();
                await Task.WhenAll(send, heartbeat);
            }
            catch (Exception ex)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    Log($"Connection failed: {ex.Message}", LogLevel.Error);
                }
            }
            finally
            {
                session.Cancel();
                _isConnected = false;
                _registered = false;
                _webSocket?.Dispose();
            }

            if (cancellationToken.IsCancellationRequested || _authFailed) break;

            _reconnectAttempts++;
            var delay = Math.Min(1000 * (1 << Math.Min(_reconnectAttempts, 6)), 60000);
            Log($"Reconnecting in {delay}ms (attempt {_reconnectAttempts})...");
            try
            {
                await Task.Delay(delay, cancellationToken);
            }
            catch (OperationCanceledException) { break; }
        }

        connected.TrySetResult();
    }

    /// <summary>
    /// Waits until each queued message is sent (default: 3 seconds).
    /// Returns false when the time is over first.
    /// </summary>
    public bool Flush(TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(3);
        var watch = Stopwatch.StartNew();

        while (true)
        {
            lock (_pending)
            {
                if (_pending.Count == 0) return true;
            }
            if (_stopped || watch.Elapsed >= limit) return false;
            Thread.Sleep(10);
        }
    }

    /// <summary>
    /// Disconnects from the backend.
    /// </summary>
    public async Task DisconnectAsync()
    {
        _stopped = true;
        _isConnected = false;

        var socket = _webSocket;
        if (socket?.State == WebSocketState.Open)
        {
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Disconnecting", limit.Token);
            }
            catch { }
        }

        _cts?.Cancel();

        Log("Disconnected from backend");
    }

    /// <summary>
    /// Sends an exception to the backend.
    /// Merges agent_id and environment into the payload alongside the ExceptionData fields.
    /// </summary>
    public void SendException(ExceptionData exception)
    {
        // Serialize the object itself, so the JSON property names of ExceptionData apply.
        var payload = JsonSerializer.SerializeToNode(exception)!.AsObject();
        payload["agent_id"] = _agentId;
        payload["environment"] = _config.Environment;

        var message = new
        {
            type = "exception",
            payload,
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };

        QueueMessage(message);
    }

    /// <summary>
    /// Sends a snapshot to the backend.
    /// </summary>
    public void SendSnapshot(SnapshotData snapshot)
    {
        var message = new
        {
            type = "snapshot",
            payload = snapshot,
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };

        QueueMessage(message);
    }

    /// <summary>
    /// Sends a breakpoint hit to the backend.
    /// </summary>
    public void SendBreakpointHit(string breakpointId, object payload)
    {
        var message = new
        {
            type = "breakpoint_hit",
            payload,
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };

        QueueMessage(message);
    }

    private async Task RegisterAsync()
    {
        var message = new
        {
            type = "register",
            payload = new
            {
                api_key = _config.ApiKey,
                agent_version = typeof(BackendConnection).Assembly.GetName().Version?.ToString(3),
                runtime = "dotnet",
                runtime_version = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                hostname = System.Environment.MachineName,
                environment = _config.Environment,
                application_name = _config.ApplicationName ?? AppDomain.CurrentDomain.FriendlyName
            }
        };

        await SendMessageAsync(message);
    }

    private void QueueMessage(object message)
    {
        // Scrub works on a JSON copy. The data of the program does not change.
        var node = JsonSerializer.SerializeToNode(message)!;
        Scrubber.Scrub(node["payload"]);
        var json = node.ToJsonString();

        lock (_pending)
        {
            if (_pending.Count >= MaxPending) _pending.Dequeue(); // the oldest message goes
            _pending.Enqueue(json);
        }
    }

    private async Task SendMessageAsync(object message)
    {
        if (_webSocket?.State != WebSocketState.Open) return;

        var json = JsonSerializer.Serialize(message);
        var bytes = Encoding.UTF8.GetBytes(json);

        await _sendLock.WaitAsync();
        try
        {
            await _webSocket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, _cts?.Token ?? CancellationToken.None);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    // A message leaves the queue only after it was sent.
    private async Task SendLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && IsConnected)
        {
            try
            {
                string? json = null;
                if (_registered)
                {
                    lock (_pending) _pending.TryPeek(out json);
                }

                if (json == null)
                {
                    await Task.Delay(20, cancellationToken);
                    continue;
                }

                var bytes = Encoding.UTF8.GetBytes(json);
                await _sendLock.WaitAsync(cancellationToken);
                try
                {
                    await _webSocket!.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken);
                }
                finally
                {
                    _sendLock.Release();
                }

                lock (_pending)
                {
                    if (_pending.TryPeek(out var head) && ReferenceEquals(head, json)) _pending.Dequeue();
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Log($"Send error: {ex.Message}", LogLevel.Error);
                _webSocket?.Abort(); // ends the receive loop, then reconnect
                break;
            }
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];

        while (!cancellationToken.IsCancellationRequested && IsConnected)
        {
            var result = await _webSocket!.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);

            if (result.MessageType == WebSocketMessageType.Close)
            {
                Log("Server closed connection");
                break;
            }

            if (result.MessageType == WebSocketMessageType.Text)
            {
                var json = Encoding.UTF8.GetString(buffer, 0, result.Count);
                HandleMessage(json);
            }
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && IsConnected)
        {
            try
            {
                await Task.Delay(_config.HeartbeatIntervalMs, cancellationToken);

                var heartbeat = new
                {
                    type = "heartbeat",
                    payload = new { timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }
                };

                await SendMessageAsync(heartbeat);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Log($"Heartbeat error: {ex.Message}", LogLevel.Warning);
            }
        }
    }

    private void HandleMessage(string json)
    {
        try
        {
            var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("type", out var typeElement)) return;
            var type = typeElement.GetString();

            Log($"Received message: {type}");

            switch (type)
            {
                case "registered":
                    _reconnectAttempts = 0;
                    _registered = true;
                    if (root.TryGetProperty("payload", out var payload) &&
                        payload.TryGetProperty("agent_id", out var agentIdElement))
                    {
                        _agentId = agentIdElement.GetString();
                        Log($"Registered with agent ID: {_agentId}");
                    }
                    break;

                case "heartbeat_ack":
                    break;

                case "set_breakpoint":
                    if (root.TryGetProperty("payload", out var bpPayload))
                    {
                        var bpJson = bpPayload.GetRawText();
                        OnBreakpointSet?.Invoke(bpJson);
                    }
                    break;

                case "remove_breakpoint":
                    if (root.TryGetProperty("payload", out var rmPayload) &&
                        rmPayload.TryGetProperty("id", out var bpId))
                    {
                        OnBreakpointRemove?.Invoke(bpId.GetString()!);
                    }
                    break;

                case "error":
                    if (root.TryGetProperty("payload", out var errPayload))
                    {
                        if (errPayload.TryGetProperty("message", out var errMsg))
                        {
                            Log($"Backend error: {errMsg.GetString()}", LogLevel.Error);
                        }

                        // Check for authentication errors - stop reconnecting
                        if (errPayload.TryGetProperty("code", out var errCode))
                        {
                            var code = errCode.GetString();
                            if (code == "auth_error" || code == "invalid_api_key")
                            {
                                Log("Authentication failed - stopping reconnection", LogLevel.Error);
                                _authFailed = true;
                                _ = DisconnectAsync();
                            }
                        }
                    }
                    break;
            }

            OnMessage?.Invoke(root);
        }
        catch (Exception ex)
        {
            Log($"Error handling message: {ex.Message}", LogLevel.Error);
        }
    }

    private void Log(string message, LogLevel level = LogLevel.Information)
    {
        if (_config.Debug || level >= LogLevel.Warning)
        {
            _logger?.Log(level, "[AIVory Monitor] {Message}", message);
            if (_config.Debug)
            {
                Console.WriteLine($"[AIVory Monitor] {message}");
            }
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _cts?.Cancel();
        _webSocket?.Dispose();
        _cts?.Dispose();
        _sendLock.Dispose();
    }
}
