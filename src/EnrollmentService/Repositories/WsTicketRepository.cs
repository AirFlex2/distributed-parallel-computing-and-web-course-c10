using Npgsql;

namespace EnrollmentService.Repositories;

public sealed record ConsumedWsTicket(
    string UserId,
    string SessionTokenHash
);

public sealed class WsTicketRepository
{
    private readonly IDbConnectionFactory _connectionFactory;

    public WsTicketRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task CreateTicketAsync(
        string ticketHash,
        string userId,
        string sessionTokenHash,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO ws_tickets (
                ticket_hash, user_id, session_token_hash, created_at, expires_at, consumed_at, consumed_by_instance
            ) VALUES (
                @ticketHash, @userId, @sessionHash, NOW(), @expiresAt, NULL, NULL
            );", conn);
        cmd.Parameters.AddWithValue("ticketHash", ticketHash);
        cmd.Parameters.AddWithValue("userId", userId);
        cmd.Parameters.AddWithValue("sessionHash", sessionTokenHash);
        cmd.Parameters.AddWithValue("expiresAt", expiresAt);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Атомарне одноразове споживання WebSocket-квитка з одночасною перевіркою строку дії (30 с)
    /// та чинності конкретної серверної сесії. Безпечне при гонці між gateway-a та gateway-b.
    /// </summary>
    public async Task<ConsumedWsTicket?> TryConsumeValidTicketAtomicAsync(
        string ticketHash,
        string gatewayInstanceId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(@"
            UPDATE ws_tickets wt
            SET consumed_at = NOW(),
                consumed_by_instance = @instance
            FROM web_auth_tokens wat
            WHERE wt.ticket_hash = @ticketHash
              AND wt.consumed_at IS NULL
              AND wt.expires_at > NOW()
              AND wat.token_hash = wt.session_token_hash
              AND wat.revoked_at IS NULL
              AND wat.expires_at > NOW()
            RETURNING wt.user_id, wt.session_token_hash;", conn);
        cmd.Parameters.AddWithValue("ticketHash", ticketHash);
        cmd.Parameters.AddWithValue("instance", gatewayInstanceId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ConsumedWsTicket(reader.GetString(0), reader.GetString(1));
    }
}
