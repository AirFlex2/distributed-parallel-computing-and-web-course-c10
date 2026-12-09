using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace EnrollmentService.Services;

/// <summary>
/// Локальний реєстр активних WebSocket-з'єднань конкретного екземпляра шлюзу (gateway-a / gateway-b).
/// З'єднання не зберігаються у PostgreSQL; кожний сокет має послідовний замок відправлення (_sendLock)
/// та закривається з кодом 1008 при logout конкретної сесії або 1012 при SIGTERM.
/// </summary>
public sealed class GatewayConnectionRegistry
{
    private sealed class ClientConnection
    {
        public Guid ConnectionId { get; }
        public string UserId { get; }
        public string SessionTokenHash { get; }
        public WebSocket Socket { get; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);

        public ClientConnection(Guid connectionId, string userId, string sessionTokenHash, WebSocket socket)
        {
            ConnectionId = connectionId;
            UserId = userId;
            SessionTokenHash = sessionTokenHash;
            Socket = socket;
        }
    }

    private readonly ConcurrentDictionary<Guid, ClientConnection> _connections = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _recentlyRevokedSessions = new();
    private volatile bool _isDraining;
    private int _shutdownInitiated;

    public bool IsDraining => _isDraining;
    public int ActiveConnectionCount => _connections.Count;

    public bool TryRegisterConnection(
        Guid connectionId,
        string userId,
        string sessionTokenHash,
        WebSocket socket)
    {
        if (_isDraining || _recentlyRevokedSessions.ContainsKey(sessionTokenHash))
        {
            return false;
        }

        var entry = new ClientConnection(connectionId, userId, sessionTokenHash, socket);
        _connections[connectionId] = entry;

        // Повторна перевірка після реєстрації для закриття вікна гонки з паралельним session.revoked
        if (_isDraining || _recentlyRevokedSessions.ContainsKey(sessionTokenHash))
        {
            _connections.TryRemove(connectionId, out _);
            return false;
        }

        return true;
    }

    public void UnregisterConnection(Guid connectionId)
    {
        if (_connections.TryRemove(connectionId, out var conn))
        {
            conn.SendLock.Dispose();
        }
    }

    public bool IsSessionRecentlyRevoked(string sessionTokenHash)
        => _recentlyRevokedSessions.ContainsKey(sessionTokenHash);

    public async Task<bool> SendTextSequentialAsync(
        Guid connectionId,
        string jsonPayload,
        CancellationToken cancellationToken = default)
    {
        if (!_connections.TryGetValue(connectionId, out var conn))
        {
            return false;
        }

        return await SendTextInternalAsync(conn, jsonPayload, cancellationToken);
    }

    public async Task<int> SendNotificationToUserAsync(
        string userId,
        string notificationJson,
        CancellationToken cancellationToken = default)
    {
        var targets = _connections.Values
            .Where(c => string.Equals(c.UserId, userId, StringComparison.Ordinal))
            .ToArray();

        int delivered = 0;
        foreach (var conn in targets)
        {
            if (await SendTextInternalAsync(conn, notificationJson, cancellationToken))
            {
                delivered++;
            }
        }
        return delivered;
    }

    public async Task<int> BroadcastSystemEventToAllAsync(
        string jsonPayload,
        CancellationToken cancellationToken = default)
    {
        var targets = _connections.Values.ToArray();
        int delivered = 0;
        foreach (var conn in targets)
        {
            if (await SendTextInternalAsync(conn, jsonPayload, cancellationToken))
            {
                delivered++;
            }
        }
        return delivered;
    }

    public async Task<int> CloseSessionConnectionsAsync(
        string sessionTokenHash,
        WebSocketCloseStatus closeCode,
        string reason,
        CancellationToken cancellationToken = default)
    {
        _recentlyRevokedSessions[sessionTokenHash] = DateTimeOffset.UtcNow;
        PruneRevokedSessionsCache();

        var targets = _connections.Values
            .Where(c => string.Equals(c.SessionTokenHash, sessionTokenHash, StringComparison.Ordinal))
            .ToArray();

        int closed = 0;
        foreach (var conn in targets)
        {
            if (await CloseConnectionSafeAsync(conn, closeCode, reason, cancellationToken))
            {
                closed++;
            }
        }
        return closed;
    }

    public async Task<int> BeginShutdownDrainAsync(
        string instanceId,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _shutdownInitiated, 1);
        _isDraining = true;

        var snapshot = _connections.Values.ToArray();
        int closed = 0;
        foreach (var conn in snapshot)
        {
            // Код закриття 1012 (Service Restart) для Web ЛР6 О6.3
            if (await CloseConnectionSafeAsync(conn, (WebSocketCloseStatus)1012, $"Gateway {instanceId} restarting", cancellationToken))
            {
                closed++;
            }
        }
        return closed;
    }

    private static async Task<bool> SendTextInternalAsync(
        ClientConnection conn,
        string payload,
        CancellationToken cancellationToken)
    {
        if (conn.Socket.State != WebSocketState.Open)
        {
            return false;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        try
        {
            await conn.SendLock.WaitAsync(cancellationToken);
        }
        catch
        {
            return false;
        }

        try
        {
            if (conn.Socket.State != WebSocketState.Open)
            {
                return false;
            }

            await conn.Socket.SendAsync(
                new ArraySegment<byte>(bytes),
                WebSocketMessageType.Text,
                endOfMessage: true,
                cancellationToken);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { conn.SendLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private static async Task<bool> CloseConnectionSafeAsync(
        ClientConnection conn,
        WebSocketCloseStatus closeCode,
        string reason,
        CancellationToken cancellationToken)
    {
        try
        {
            await conn.SendLock.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        }
        catch
        {
            return false;
        }

        try
        {
            if (conn.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await conn.Socket.CloseOutputAsync(closeCode, reason, timeoutCts.Token);
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { conn.SendLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private void PruneRevokedSessionsCache()
    {
        if (_recentlyRevokedSessions.Count <= 512)
        {
            return;
        }

        DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddMinutes(-10);
        foreach (var kv in _recentlyRevokedSessions)
        {
            if (kv.Value < cutoff)
            {
                _recentlyRevokedSessions.TryRemove(kv.Key, out _);
            }
        }
    }
}
