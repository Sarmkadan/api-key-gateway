// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// Repository implementation for audit log data persistence
// =============================================================================

using System.Data.Common;
using ApiKeyGateway.Data;
using ApiKeyGateway.Domain.Enums; // Added for AuditAction enum
using ApiKeyGateway.Domain.Exceptions;
using ApiKeyGateway.Domain.Models;
using ApiKeyGateway.Services;
using ApiKeyGateway.Utilities;

namespace ApiKeyGateway.Repositories;

/// <summary>
/// Repository implementation for audit log data persistence
/// </summary>
public class AuditLogRepository : IAuditLogRepository
{
    private readonly IDbConnection _connection;
    private readonly ILogger<AuditLogRepository> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AuditLogRepository"/> class.
    /// </summary>
    /// <param name="connection">Database connection used for audit log queries.</param>
    /// <param name="logger">Logger for repository operations.</param>
    public AuditLogRepository(IDbConnection connection, ILogger<AuditLogRepository> logger)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Creates a new audit log entry
    /// </summary>
    public async Task CreateAsync(AuditLog log)
    {
        if (log == null)
        {
            throw new ArgumentNullException(nameof(log));
        }

        try
        {
            const string query = @"
            INSERT INTO AuditLogs
            (Id, ResourceId, ResourceType, Action, PerformedBy, PerformedAt, HttpStatusCode, SourceIp, Reason, IsSuccess)
            VALUES (@Id, @ResourceId, @ResourceType, @Action, @PerformedBy, @PerformedAt, @HttpStatusCode, @SourceIp, @Reason, @IsSuccess)";

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;
            AddParameters(cmd, log);

            await _connection.OpenAsync();
            await cmd.ExecuteNonQueryAsync();
            await _connection.CloseAsync();

            _logger.LogDebug("Audit log created: {ResourceType} {ResourceId} - {Action}",
                log.ResourceType, log.ResourceId, log.GetActionDescription());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create audit log");
            throw new DataAccessException("Failed to create audit log", "CREATE", "AuditLog", ex);
        }
    }

    /// <summary>
    /// Retrieves audit logs for a specific resource
    /// </summary>
    public async Task<List<AuditLog>> GetByResourceIdAsync(string resourceId, int limit = 100)
    {
        if (string.IsNullOrWhiteSpace(resourceId))
        {
            throw new ArgumentException("Resource ID cannot be empty", nameof(resourceId));
        }

        if (limit <= 0)
        {
            throw new ArgumentException("Limit must be positive", nameof(limit));
        }

        try
        {
            const string query = @"
            SELECT TOP (@Limit) * FROM AuditLogs
            WHERE ResourceId = @ResourceId
            ORDER BY PerformedAt DESC";

            var logs = new List<AuditLog>();

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;
            cmd.Parameters.Add(CreateParameter("@ResourceId", resourceId));
            cmd.Parameters.Add(CreateParameter("@Limit", limit));

            await _connection.OpenAsync();
            using var reader = await cmd.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                logs.Add(MapFromReader(reader));
            }

            await _connection.CloseAsync();
            return logs;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve audit logs for resource {ResourceId}", resourceId);
            throw new DataAccessException("Failed to retrieve audit logs", "SELECT", "AuditLog", ex);
        }
    }

    /// <summary>
    /// Retrieves audit logs for a time period
    /// </summary>
    public async Task<List<AuditLog>> GetByDateRangeAsync(DateTime startDate, DateTime endDate)
    {
        try
        {
            const string query = @"
            SELECT * FROM AuditLogs
            WHERE PerformedAt >= @StartDate AND PerformedAt <= @EndDate
            ORDER BY PerformedAt DESC";

            var logs = new List<AuditLog>();

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;
            cmd.Parameters.Add(CreateParameter("@StartDate", startDate));
            cmd.Parameters.Add(CreateParameter("@EndDate", endDate));

            await _connection.OpenAsync();
            using var reader = await cmd.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                logs.Add(MapFromReader(reader));
            }

            await _connection.CloseAsync();
            return logs;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve audit logs for date range");
            throw new DataAccessException("Failed to retrieve audit logs", "SELECT", "AuditLog", ex);
        }
    }

    /// <summary>
    /// Searches audit logs by action and time range.
    /// </summary>
    public async Task<List<AuditLog>> SearchAsync(AuditAction action, DateTime fromUtc, DateTime toUtc, int limit = 100, CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            throw new ArgumentException("Limit must be positive", nameof(limit));
        }

        try
        {
            const string query = @"
            SELECT TOP (@Limit) * FROM AuditLogs
            WHERE Action = @Action AND PerformedAt >= @FromUtc AND PerformedAt <= @ToUtc
            ORDER BY PerformedAt DESC";

            var logs = new List<AuditLog>();

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;
            cmd.Parameters.Add(CreateParameter("@Action", (int)action));
            cmd.Parameters.Add(CreateParameter("@FromUtc", fromUtc));
            cmd.Parameters.Add(CreateParameter("@ToUtc", toUtc));
            cmd.Parameters.Add(CreateParameter("@Limit", limit));

            await _connection.OpenAsync();
            using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                logs.Add(MapFromReader(reader));
            }

            await _connection.CloseAsync();
            return logs;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to search audit logs");
            throw new DataAccessException("Failed to search audit logs", "SELECT", "AuditLog", ex);
        }
    }

    /// <summary>
    /// Deletes audit logs older than the cutoff date
    /// </summary>
    public async Task<int> DeleteOlderThanAsync(DateTime cutoffDate)
    {
        try
        {
            const string query = "DELETE FROM AuditLogs WHERE PerformedAt < @CutoffDate";

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;
            cmd.Parameters.Add(CreateParameter("@CutoffDate", cutoffDate));

            await _connection.OpenAsync();
            var deletedCount = await cmd.ExecuteNonQueryAsync();
            await _connection.CloseAsync();

            _logger.LogInformation("Deleted {Count} audit logs older than {CutoffDate}", deletedCount, cutoffDate);
            return deletedCount;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete old audit logs");
            throw new DataAccessException("Failed to delete audit logs", "DELETE", "AuditLog", ex);
        }
    }

    /// <summary>
    /// Exports audit logs for a specific resource as XML
    /// </summary>
    public async Task<string> ExportByResourceIdToXmlAsync(string resourceId, int limit = 100, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(resourceId))
        {
            throw new ArgumentException("Resource ID cannot be empty", nameof(resourceId));
        }

        if (limit <= 0)
        {
            throw new ArgumentException("Limit must be positive", nameof(limit));
        }

        try
        {
            const string query = @"
            SELECT TOP (@Limit) * FROM AuditLogs
            WHERE ResourceId = @ResourceId
            ORDER BY PerformedAt DESC";

            var logs = new List<AuditLog>();

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;
            cmd.Parameters.Add(CreateParameter("@ResourceId", resourceId));
            cmd.Parameters.Add(CreateParameter("@Limit", limit));

            await _connection.OpenAsync();
            using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                logs.Add(MapFromReader(reader));
            }

            await _connection.CloseAsync();

            return XmlExportHelper.ToXml(logs, "AuditLogs");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to export audit logs for resource {ResourceId}", resourceId);
            throw new DataAccessException("Failed to export audit logs", "SELECT", "AuditLog", ex);
        }
    }

    /// <summary>
    /// Exports audit logs for a time period as XML
    /// </summary>
    public async Task<string> ExportByDateRangeToXmlAsync(DateTime startDate, DateTime endDate, int limit = 100, CancellationToken cancellationToken = default)
    {
        if (endDate < startDate)
        {
            throw new ArgumentException("End date must be after start date");
        }

        if (limit <= 0)
        {
            throw new ArgumentException("Limit must be positive", nameof(limit));
        }

        try
        {
            const string query = @"
            SELECT TOP (@Limit) * FROM AuditLogs
            WHERE PerformedAt >= @StartDate AND PerformedAt <= @EndDate
            ORDER BY PerformedAt DESC";

            var logs = new List<AuditLog>();

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;
            cmd.Parameters.Add(CreateParameter("@StartDate", startDate));
            cmd.Parameters.Add(CreateParameter("@EndDate", endDate));
            cmd.Parameters.Add(CreateParameter("@Limit", limit));

            await _connection.OpenAsync();
            using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                logs.Add(MapFromReader(reader));
            }

            await _connection.CloseAsync();

            return XmlExportHelper.ToXml(logs, "AuditLogs");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to export audit logs for date range");
            throw new DataAccessException("Failed to export audit logs", "SELECT", "AuditLog", ex);
        }
    }

    private AuditLog MapFromReader(DbDataReader reader) => new AuditLog
    {
        Id = reader["Id"].ToString() ?? string.Empty,
        ResourceId = reader["ResourceId"].ToString() ?? string.Empty,
        ResourceType = reader["ResourceType"].ToString() ?? string.Empty,
        Action = (Domain.Enums.AuditAction)(reader["Action"] as int? ?? 1),
        PerformedBy = reader["PerformedBy"].ToString() ?? "system",
        PerformedAt = reader["PerformedAt"] as DateTime? ?? DateTime.UtcNow,
        HttpStatusCode = reader["HttpStatusCode"] as int?,
        SourceIp = reader["SourceIp"]?.ToString(),
        Reason = reader["Reason"]?.ToString(),
        IsSuccess = (reader["IsSuccess"] as bool?) ?? true
    };

    private void AddParameters(DbCommand cmd, AuditLog log)
    {
        cmd.Parameters.Add(CreateParameter("@Id", log.Id));
        cmd.Parameters.Add(CreateParameter("@ResourceId", log.ResourceId));
        cmd.Parameters.Add(CreateParameter("@ResourceType", log.ResourceType));
        cmd.Parameters.Add(CreateParameter("@Action", (int)log.Action));
        cmd.Parameters.Add(CreateParameter("@PerformedBy", log.PerformedBy));
        cmd.Parameters.Add(CreateParameter("@PerformedAt", log.PerformedAt));
        cmd.Parameters.Add(CreateParameter("@HttpStatusCode", (object?)log.HttpStatusCode ?? DBNull.Value));
        cmd.Parameters.Add(CreateParameter("@SourceIp", (object?)log.SourceIp ?? DBNull.Value));
        cmd.Parameters.Add(CreateParameter("@Reason", (object?)log.Reason ?? DBNull.Value));
        cmd.Parameters.Add(CreateParameter("@IsSuccess", log.IsSuccess));
    }

    private DbParameter CreateParameter(string name, object? value)
    {
        var param = _connection.CreateParameter();
        param.ParameterName = name;
        param.Value = value ?? DBNull.Value;
        return param;
    }
}
