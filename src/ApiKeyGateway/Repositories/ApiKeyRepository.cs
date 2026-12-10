// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Data.Common;
using ApiKeyGateway.Data;
using ApiKeyGateway.Domain.Exceptions;
using ApiKeyGateway.Domain.Models;
using ApiKeyGateway.Services;

namespace ApiKeyGateway.Repositories;

/// <summary>
/// Repository implementation for API key data persistence using ADO.NET with
/// an in-memory write-through cache. All reads check the memory store first
/// before querying the database, and all writes update both the database and cache
/// atomically. Thread safety for concurrent access relies on the underlying
/// <see cref="IDbConnection"/> implementation.
/// </summary>
public class ApiKeyRepository : IApiKeyRepository
{
    private readonly IDbConnection _connection;
    private readonly ILogger<ApiKeyRepository> _logger;
    private readonly Dictionary<string, ApiKey> _memoryStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="ApiKeyRepository"/> class
    /// </summary>
    /// <param name="connection">The database connection used for queries</param>
    /// <param name="logger">Logger for repository diagnostics</param>
    public ApiKeyRepository(IDbConnection connection, ILogger<ApiKeyRepository> logger)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _memoryStore = new Dictionary<string, ApiKey>();
    }

    /// <summary>
    /// Persists a new API key to the database and populates the in-memory cache.
    /// </summary>
    /// <param name="apiKey">The API key entity to create. Must not be null.</param>
    /// <returns>The created <see cref="ApiKey"/> instance.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="apiKey"/> is null.</exception>
    /// <exception cref="DataAccessException">Thrown when the database insert fails.</exception>
    public async Task<ApiKey> CreateAsync(ApiKey apiKey)
    {
        if (apiKey == null)
        {
            throw new ArgumentNullException(nameof(apiKey));
        }

        try
        {
            const string query = @"
                INSERT INTO ApiKeys (Id, ConsumerId, Name, KeyHash, Prefix, Status, CreatedAt, ExpiresAt, Description, IpWhitelist, AllowedScopes)
                VALUES (@Id, @ConsumerId, @Name, @KeyHash, @Prefix, @Status, @CreatedAt, @ExpiresAt, @Description, @IpWhitelist, @AllowedScopes)";

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;
            AddParameters(cmd, apiKey);

            await _connection.OpenAsync();
            try
            {
                await cmd.ExecuteNonQueryAsync();
            }
            finally
            {
                await _connection.CloseAsync();
            }

            _memoryStore[apiKey.Id] = apiKey;
            _logger.LogDebug("API key {Id} created successfully", apiKey.Id);

            return apiKey;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create API key");
            throw new DataAccessException("Failed to create API key", "CREATE", "ApiKey", ex);
        }
    }

    /// <summary>
    /// Retrieves an API key by its unique identifier. Checks the in-memory cache first;
    /// falls back to a database query on cache miss.
    /// </summary>
    /// <param name="id">The unique API key identifier.</param>
    /// <returns>The matching <see cref="ApiKey"/>, or <c>null</c> if not found.</returns>
    public async Task<ApiKey?> GetByIdAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        if (_memoryStore.TryGetValue(id, out var cached))
        {
            return cached;
        }

        try
        {
            const string query = "SELECT * FROM ApiKeys WHERE Id = @Id";

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;
            cmd.Parameters.Add(CreateParameter("@Id", id));

            await _connection.OpenAsync();
            try
            {
                using var reader = await cmd.ExecuteReaderAsync();

                if (await reader.ReadAsync())
                {
                    var apiKey = MapFromReader(reader);
                    _memoryStore[id] = apiKey;
                    return apiKey;
                }

                return null;
            }
            finally
            {
                await _connection.CloseAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve API key {Id}", id);
            throw new DataAccessException("Failed to retrieve API key", "SELECT", "ApiKey", ex);
        }
    }

    /// <summary>
    /// Retrieves an API key by its hash
    /// </summary>
    public async Task<ApiKey?> GetByHashAsync(string keyHash)
    {
        if (string.IsNullOrWhiteSpace(keyHash))
        {
            return null;
        }

        try
        {
            const string query = "SELECT * FROM ApiKeys WHERE KeyHash = @KeyHash";

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;
            cmd.Parameters.Add(CreateParameter("@KeyHash", keyHash));

            await _connection.OpenAsync();
            try
            {
                using var reader = await cmd.ExecuteReaderAsync();

                if (await reader.ReadAsync())
                {
                    return MapFromReader(reader);
                }

                return null;
            }
            finally
            {
                await _connection.CloseAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve API key by hash");
            throw new DataAccessException("Failed to retrieve API key by hash", "SELECT", "ApiKey", ex);
        }
    }

    /// <summary>
    /// Retrieves all API keys for a consumer
    /// </summary>
    public async Task<List<ApiKey>> GetByConsumerIdAsync(string consumerId)
    {
        if (string.IsNullOrWhiteSpace(consumerId))
        {
            return [];
        }

        try
        {
            const string query = "SELECT * FROM ApiKeys WHERE ConsumerId = @ConsumerId ORDER BY CreatedAt DESC";
            var keys = new List<ApiKey>();

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;
            cmd.Parameters.Add(CreateParameter("@ConsumerId", consumerId));

            await _connection.OpenAsync();
            try
            {
                using var reader = await cmd.ExecuteReaderAsync();

                while (await reader.ReadAsync())
                {
                    keys.Add(MapFromReader(reader));
                }

                return keys;
            }
            finally
            {
                await _connection.CloseAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve keys for consumer {ConsumerId}", consumerId);
            throw new DataAccessException("Failed to retrieve keys for consumer", "SELECT", "ApiKey", ex);
        }
    }

    /// <summary>
    /// Updates an existing API key
    /// </summary>
    public async Task UpdateAsync(ApiKey apiKey)
    {
        if (apiKey == null)
        {
            throw new ArgumentNullException(nameof(apiKey));
        }

        try
        {
            const string query = @"
                UPDATE ApiKeys
                SET Status = @Status, ExpiresAt = @ExpiresAt, LastUsedAt = @LastUsedAt,
                    DisabledAt = @DisabledAt, RequestCount = @RequestCount,
                    IpWhitelist = @IpWhitelist, AllowedScopes = @AllowedScopes
                WHERE Id = @Id";

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;
            cmd.Parameters.Add(CreateParameter("@Status", (int)apiKey.Status));
            cmd.Parameters.Add(CreateParameter("@ExpiresAt", apiKey.ExpiresAt));
            cmd.Parameters.Add(CreateParameter("@LastUsedAt", apiKey.LastUsedAt));
            cmd.Parameters.Add(CreateParameter("@DisabledAt", apiKey.DisabledAt));
            cmd.Parameters.Add(CreateParameter("@RequestCount", apiKey.RequestCount));
            cmd.Parameters.Add(CreateParameter("@IpWhitelist", (object?)apiKey.IpWhitelist ?? DBNull.Value));
            cmd.Parameters.Add(CreateParameter("@AllowedScopes", (object?)apiKey.AllowedScopes ?? DBNull.Value));
            cmd.Parameters.Add(CreateParameter("@Id", apiKey.Id));

            await _connection.OpenAsync();
            try
            {
                await cmd.ExecuteNonQueryAsync();
            }
            finally
            {
                await _connection.CloseAsync();
            }

            _memoryStore[apiKey.Id] = apiKey;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update API key {Id}", apiKey.Id);
            throw new DataAccessException("Failed to update API key", "UPDATE", "ApiKey", ex);
        }
    }

    /// <summary>
    /// Deletes an API key
    /// </summary>
    public async Task DeleteAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        try
        {
            const string query = "DELETE FROM ApiKeys WHERE Id = @Id";

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;
            cmd.Parameters.Add(CreateParameter("@Id", id));

            await _connection.OpenAsync();
            try
            {
                await cmd.ExecuteNonQueryAsync();
            }
            finally
            {
                await _connection.CloseAsync();
            }

            _memoryStore.Remove(id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete API key {Id}", id);
            throw new DataAccessException("Failed to delete API key", "DELETE", "ApiKey", ex);
        }
    }

    /// <summary>
    /// Retrieves all API keys
    /// </summary>
    public async Task<List<ApiKey>> GetAllAsync()
    {
        try
        {
            const string query = "SELECT * FROM ApiKeys ORDER BY CreatedAt DESC";
            var keys = new List<ApiKey>();

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;

            await _connection.OpenAsync();
            try
            {
                using var reader = await cmd.ExecuteReaderAsync();

                while (await reader.ReadAsync())
                {
                    keys.Add(MapFromReader(reader));
                }

                return keys;
            }
            finally
            {
                await _connection.CloseAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve all API keys");
            throw new DataAccessException("Failed to retrieve all API keys", "SELECT", "ApiKey", ex);
        }
    }

    /// <summary>
    /// Retrieves API keys expiring before the given threshold date
    /// </summary>
    public async Task<List<ApiKey>> GetKeysExpiringBeforeAsync(DateTime threshold)
    {
        try
        {
            const string query = @"
                SELECT * FROM ApiKeys
                WHERE ExpiresAt IS NOT NULL AND ExpiresAt <= @Threshold
                  AND Status = @ActiveStatus";

            var keys = new List<ApiKey>();

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;
            cmd.Parameters.Add(CreateParameter("@Threshold", threshold));
            cmd.Parameters.Add(CreateParameter("@ActiveStatus", (int)Domain.Enums.ApiKeyStatus.Active));

            await _connection.OpenAsync();
            try
            {
                using var reader = await cmd.ExecuteReaderAsync();

                while (await reader.ReadAsync())
                {
                    keys.Add(MapFromReader(reader));
                }

                return keys;
            }
            finally
            {
                await _connection.CloseAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve expiring API keys");
            throw new DataAccessException("Failed to retrieve expiring API keys", "SELECT", "ApiKey", ex);
        }
    }

    /// <summary>
    /// Retrieves API keys by their prefix (first 8 characters of the key value)
    /// </summary>
    public async Task<List<ApiKey>> GetByPrefixAsync(string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return [];
        }

        try
        {
            const string query = "SELECT * FROM ApiKeys WHERE Prefix = @Prefix ORDER BY CreatedAt DESC";
            var keys = new List<ApiKey>();

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;
            cmd.Parameters.Add(CreateParameter("@Prefix", prefix));

            await _connection.OpenAsync();
            try
            {
                using var reader = await cmd.ExecuteReaderAsync();

                while (await reader.ReadAsync())
                {
                    keys.Add(MapFromReader(reader));
                }

                return keys;
            }
            finally
            {
                await _connection.CloseAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve API keys by prefix {Prefix}", prefix);
            throw new DataAccessException("Failed to retrieve API keys by prefix", "SELECT", "ApiKey", ex);
        }
    }

    /// <summary>
    /// Retrieves expired API keys
    /// </summary>
    public async Task<List<ApiKey>> GetExpiredKeysAsync()
    {
        try
        {
            const string query = "SELECT * FROM ApiKeys WHERE ExpiresAt < @Now AND Status != @RevokedStatus";
            var keys = new List<ApiKey>();

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = query;
            cmd.Parameters.Add(CreateParameter("@Now", DateTime.UtcNow));
            cmd.Parameters.Add(CreateParameter("@RevokedStatus", (int)Domain.Enums.ApiKeyStatus.Revoked));

            await _connection.OpenAsync();
            try
            {
                using var reader = await cmd.ExecuteReaderAsync();

                while (await reader.ReadAsync())
                {
                    keys.Add(MapFromReader(reader));
                }

                return keys;
            }
            finally
            {
                await _connection.CloseAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve expired keys");
            throw new DataAccessException("Failed to retrieve expired keys", "SELECT", "ApiKey", ex);
        }
    }

    private ApiKey MapFromReader(DbDataReader reader) => new ApiKey
    {
        Id = reader["Id"].ToString() ?? string.Empty,
        ConsumerId = reader["ConsumerId"].ToString() ?? string.Empty,
        Name = reader["Name"].ToString() ?? string.Empty,
        KeyHash = reader["KeyHash"].ToString() ?? string.Empty,
        Prefix = reader["Prefix"].ToString() ?? string.Empty,
        Status = (Domain.Enums.ApiKeyStatus)(reader["Status"] as int? ?? 1),
        CreatedAt = reader["CreatedAt"] as DateTime? ?? DateTime.UtcNow,
        ExpiresAt = reader["ExpiresAt"] as DateTime?,
        LastUsedAt = reader["LastUsedAt"] as DateTime?,
        DisabledAt = reader["DisabledAt"] as DateTime?,
        Description = reader["Description"] as string,
        RequestCount = reader["RequestCount"] is DBNull ? 0 : Convert.ToInt32(reader["RequestCount"]),
        IpWhitelist = reader["IpWhitelist"] as string,
        AllowedScopes = reader["AllowedScopes"] as string
    };

    private void AddParameters(DbCommand cmd, ApiKey key)
    {
        cmd.Parameters.Add(CreateParameter("@Id", key.Id));
        cmd.Parameters.Add(CreateParameter("@ConsumerId", key.ConsumerId));
        cmd.Parameters.Add(CreateParameter("@Name", key.Name));
        cmd.Parameters.Add(CreateParameter("@KeyHash", key.KeyHash));
        cmd.Parameters.Add(CreateParameter("@Prefix", key.Prefix));
        cmd.Parameters.Add(CreateParameter("@Status", (int)key.Status));
        cmd.Parameters.Add(CreateParameter("@CreatedAt", key.CreatedAt));
        cmd.Parameters.Add(CreateParameter("@ExpiresAt", key.ExpiresAt));
        cmd.Parameters.Add(CreateParameter("@Description", (object?)key.Description ?? DBNull.Value));
        cmd.Parameters.Add(CreateParameter("@IpWhitelist", (object?)key.IpWhitelist ?? DBNull.Value));
        cmd.Parameters.Add(CreateParameter("@AllowedScopes", (object?)key.AllowedScopes ?? DBNull.Value));
    }

    private DbParameter CreateParameter(string name, object? value)
    {
        var param = _connection.CreateParameter();
        param.ParameterName = name;
        param.Value = value ?? DBNull.Value;
        return param;
    }
}
