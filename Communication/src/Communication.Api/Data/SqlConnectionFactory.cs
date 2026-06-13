using Communication.Options;
using Microsoft.Data.SqlClient;

namespace Communication.Data;

public interface IDbConnectionFactory
{
    Task<SqlConnection> OpenAsync(CancellationToken ct = default);
}

public sealed class SqlConnectionFactory(CommunicationOptions options) : IDbConnectionFactory
{
    private readonly string _connectionString = options.Db.ConnectionString;

    public async Task<SqlConnection> OpenAsync(CancellationToken ct = default)
    {
        var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        return conn;
    }
}

/// <summary>
/// Waits for SQL Server to be reachable at startup (mirrors the Node connect
/// retry loop) so the app doesn't crash if the DB container/host is still
/// coming up. Fails fast after the retry budget is exhausted.
/// </summary>
public sealed class DatabaseReadinessService(
    IDbConnectionFactory factory,
    ILogger<DatabaseReadinessService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var conn = await factory.OpenAsync(cancellationToken);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT 1";
                await cmd.ExecuteScalarAsync(cancellationToken);
                logger.LogInformation("connected to SQL Server");
                return;
            }
            catch (Exception ex) when (attempt < 30 && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("DB connect attempt {Attempt} failed: {Message}; retrying in 2s",
                    attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
