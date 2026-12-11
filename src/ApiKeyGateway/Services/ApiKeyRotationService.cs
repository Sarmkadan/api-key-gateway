// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using ApiKeyGateway.Configuration;
using ApiKeyGateway.Domain.Exceptions;
using ApiKeyGateway.Domain.Models;
using Microsoft.Extensions.Options;

namespace ApiKeyGateway.Services;

/// <summary>
/// Result of a single key rotation operation
/// </summary>
public class RotationResult
{
    /// <summary>The ID of the original (old) key that was rotated</summary>
    public string OldKeyId { get; init; } = string.Empty;

    /// <summary>The ID of the newly created replacement key</summary>
    public string NewKeyId { get; init; } = string.Empty;

    /// <summary>Consumer who owns both keys</summary>
    public string ConsumerId { get; init; } = string.Empty;

    /// <summary>Whether the rotation succeeded</summary>
    public bool Success { get; init; }

    /// <summary>Reason for failure, if any</summary>
    public string? FailureReason { get; init; }

    /// <summary>When the new key expires</summary>
    public DateTime? NewKeyExpiresAt { get; init; }

    /// <summary>
    /// UTC time until which the old key still authenticates during the grace period.
    /// <c>null</c> when the old key was revoked immediately.
    /// </summary>
    public DateTime? OldKeyValidUntil { get; init; }
}

/// <summary>
/// Manages automated and manual API key rotation.
/// Rotation creates a new key that inherits the old key's metadata and
/// then revokes the old key so callers must upgrade to the new value.
/// </summary>
public interface IApiKeyRotationService
{
    /// <summary>
    /// Rotates a single key by ID, creating a replacement and revoking the original.
    /// </summary>
    /// <param name="keyId">The ID of the key to rotate.</param>
    /// <param name="newExpirationDays">
    /// Expiration for the new key in days. When <paramref name="newExpirationDays"/> is <c>null</c> the same TTL as the
    /// original key is used; if the original had no expiry the new key also has none.
    /// </param>
    /// <returns>Result of the rotation operation.</returns>
    Task<RotationResult> RotateKeyAsync(string keyId, int? newExpirationDays = null);

    /// <summary>
    /// Rotates a single key by ID, keeping the original valid for <paramref name="gracePeriod"/> when it is positive.
    /// </summary>
    /// <param name="keyId">The ID of the key to rotate.</param>
    /// <param name="newExpirationDays">
    /// Expiration for the new key in days. When <c>null</c> the same TTL as the original key is used.
    /// </param>
    /// <param name="gracePeriod">
    /// How long the old key keeps working. When positive, the old key is not revoked; its expiry becomes the earlier of
    /// its current expiry and now + grace period. When <c>null</c> or zero, the old key is revoked immediately.
    /// </param>
    /// <returns>Result of the rotation operation.</returns>
    /// <exception cref="ValidationException">Thrown when <paramref name="gracePeriod"/> is negative.</exception>
    Task<RotationResult> RotateKeyAsync(string keyId, int? newExpirationDays, TimeSpan? gracePeriod);

    /// <summary>
    /// Rotates all active keys whose expiry falls within <paramref name="warningDays"/> from now.
    /// Useful for proactive rotation of keys approaching expiration.
    /// </summary>
    /// <param name="warningDays">Look-ahead window in days (default 7).</param>
    /// <param name="newExpirationDays">
    /// Expiration for the replacement keys. Defaults to the same TTL as each original.
    /// </param>
    /// <returns>List of rotation results for all keys processed.</returns>
    Task<List<RotationResult>> RotateExpiringSoonAsync(int warningDays = 7, int? newExpirationDays = null);
}

/// <summary>
/// Default implementation of <see cref="IApiKeyRotationService"/>.
/// </summary>
public partial class ApiKeyRotationService : IApiKeyRotationService
{
    private static partial class Log
    {
        [LoggerMessage(
            EventId = 4100,
            Level = LogLevel.Information,
            Message = "Rotated API key {OldKeyId} → {NewKeyId} for consumer {ConsumerId}")]
        public static partial void KeyRotated(
            ILogger logger,
            string oldKeyId,
            string newKeyId,
            string consumerId);

        [LoggerMessage(
            EventId = 4101,
            Level = LogLevel.Error,
            Message = "Failed to rotate API key {ApiKeyId}")]
        public static partial void KeyRotationFailed(
            ILogger logger,
            Exception exception,
            string apiKeyId);

        [LoggerMessage(
            EventId = 4102,
            Level = LogLevel.Information,
            Message = "Found {Count} API keys expiring within {Days} days")]
        public static partial void ExpiringKeysFound(
            ILogger logger,
            int count,
            int days);

        [LoggerMessage(
            EventId = 4103,
            Level = LogLevel.Information,
            Message = "Key rotation complete: {Succeeded}/{Total} keys rotated successfully")]
        public static partial void RotationCompleted(
            ILogger logger,
            int succeeded,
            int total);
    }

    // Shared across instances: the service is scoped, so an instance field would give each request its own lock.
    private static readonly Dictionary<string, KeyRotationLock> _rotationLocks = new(StringComparer.Ordinal);
    private static readonly object _rotationLocksGate = new();

    private readonly IApiKeyService _apiKeyService;
    private readonly IApiKeyRepository _repository;
    private readonly ILogger<ApiKeyRotationService> _logger;
    private readonly TimeSpan _defaultGracePeriod;

    /// <summary>
    /// Initializes a new instance of the <see cref="ApiKeyRotationService"/> class
    /// </summary>
    /// <param name="apiKeyService">Service used to generate and manage API keys</param>
    /// <param name="repository">Repository used to load and persist API keys</param>
    /// <param name="logger">Logger for rotation diagnostics</param>
    /// <param name="options">Rotation options supplying the default grace period. When <c>null</c>, rotation revokes the old key immediately.</param>
    /// <exception cref="ConfigurationException">Thrown when <c>GracePeriodDays</c> is negative.</exception>
    public ApiKeyRotationService(
        IApiKeyService apiKeyService,
        IApiKeyRepository repository,
        ILogger<ApiKeyRotationService> logger,
        IOptions<KeyRotationOptions>? options = null)
    {
        _apiKeyService = apiKeyService ?? throw new ArgumentNullException(nameof(apiKeyService));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var graceDays = options?.Value.GracePeriodDays ?? 0;
        if (graceDays < 0)
        {
            throw new ConfigurationException("Grace period days cannot be negative", KeyRotationOptions.SectionName + ":GracePeriodDays");
        }

        _defaultGracePeriod = TimeSpan.FromDays(graceDays);
    }

    /// <inheritdoc/>
    public Task<RotationResult> RotateKeyAsync(string keyId, int? newExpirationDays = null)
        => RotateKeyAsync(keyId, newExpirationDays, _defaultGracePeriod);

    /// <inheritdoc/>
    public async Task<RotationResult> RotateKeyAsync(string keyId, int? newExpirationDays, TimeSpan? gracePeriod)
    {
        if (string.IsNullOrWhiteSpace(keyId))
        {
            throw new ValidationException("Key ID cannot be empty", nameof(keyId), keyId);
        }

        if (newExpirationDays.HasValue && newExpirationDays <= 0)
        {
            throw new ValidationException("Expiration days must be positive", nameof(newExpirationDays), newExpirationDays);
        }

        if (gracePeriod is { } requestedGrace && requestedGrace < TimeSpan.Zero)
        {
            throw new ValidationException("Grace period cannot be negative", nameof(gracePeriod), gracePeriod);
        }

        // Acquire a per-key lock to prevent concurrent rotations of the same key
        var keyLock = AcquireRotationLock(keyId);
        await keyLock.Semaphore.WaitAsync();

        ApiKey? oldKey = null;
        try
        {
            oldKey = await _repository.GetByIdAsync(keyId);
            if (oldKey is null)
            {
                return new RotationResult
                {
                    OldKeyId = keyId,
                    Success = false,
                    FailureReason = "Key not found"
                };
            }

            if (!oldKey.IsActive)
            {
                return new RotationResult
                {
                    OldKeyId = keyId,
                    ConsumerId = oldKey.ConsumerId,
                    Success = false,
                    FailureReason = $"Key is not active (status: {oldKey.Status})"
                };
            }

            // Determine expiration for the new key
            int? expirationDays = newExpirationDays;
            if (expirationDays is null && oldKey.ExpiresAt.HasValue)
            {
                // Give the same TTL the original key had from its creation date
                var originalTtl = (oldKey.ExpiresAt.Value - oldKey.CreatedAt).TotalDays;
                expirationDays = (int)Math.Ceiling(originalTtl);
            }

            var newKey = await _apiKeyService.CreateKeyAsync(
                oldKey.ConsumerId,
                $"{oldKey.Name} (rotated {DateTime.UtcNow:yyyy-MM-dd})",
                expirationDays);

            // Carry over metadata, IP whitelist and scope restrictions
            newKey.IpWhitelist = oldKey.IpWhitelist;
            newKey.AllowedScopes = oldKey.AllowedScopes;
            if (oldKey.Metadata.Count > 0)
            {
                await _apiKeyService.UpdateKeyMetadataAsync(newKey.Id, oldKey.Metadata);
            }

            // Persist whitelist/scope on the new key
            await _repository.UpdateAsync(newKey);

            DateTime? oldKeyValidUntil = null;
            if (gracePeriod is { } grace && grace > TimeSpan.Zero)
            {
                // Keep the old key working until the grace period ends; IsExpired retires it automatically
                var graceEnd = DateTime.UtcNow + grace;
                oldKey.ExpiresAt = oldKey.ExpiresAt is { } currentExpiry && currentExpiry < graceEnd
                    ? currentExpiry
                    : graceEnd;
                await _repository.UpdateAsync(oldKey);
                oldKeyValidUntil = oldKey.ExpiresAt;
            }
            else
            {
                // Revoke the old key immediately
                await _apiKeyService.RevokeKeyAsync(keyId);
            }

            Log.KeyRotated(_logger, keyId, newKey.Id, oldKey.ConsumerId);

            return new RotationResult
            {
                OldKeyId = keyId,
                NewKeyId = newKey.Id,
                ConsumerId = oldKey.ConsumerId,
                Success = true,
                NewKeyExpiresAt = newKey.ExpiresAt,
                OldKeyValidUntil = oldKeyValidUntil
            };
        }
        catch (Exception ex)
        {
            Log.KeyRotationFailed(_logger, ex, keyId);
            return new RotationResult
            {
                OldKeyId = keyId,
                ConsumerId = oldKey?.ConsumerId ?? string.Empty,
                Success = false,
                FailureReason = ex.Message
            };
        }
        finally
        {
            keyLock.Semaphore.Release();
            ReleaseRotationLock(keyId, keyLock);
        }
    }

    /// <summary>
    /// Returns the rotation lock for a key, creating it if needed, and increments its reference count.
    /// Every caller must pair this with <see cref="ReleaseRotationLock"/>.
    /// </summary>
    private static KeyRotationLock AcquireRotationLock(string keyId)
    {
        lock (_rotationLocksGate)
        {
            if (!_rotationLocks.TryGetValue(keyId, out var keyLock))
            {
                keyLock = new KeyRotationLock();
                _rotationLocks[keyId] = keyLock;
            }

            keyLock.ReferenceCount++;
            return keyLock;
        }
    }

    /// <summary>
    /// Decrements the reference count of a rotation lock and removes it once no caller holds or waits for it.
    /// </summary>
    private static void ReleaseRotationLock(string keyId, KeyRotationLock keyLock)
    {
        lock (_rotationLocksGate)
        {
            keyLock.ReferenceCount--;
            if (keyLock.ReferenceCount == 0)
            {
                _rotationLocks.Remove(keyId);
            }
        }
    }

    /// <summary>
    /// Per-key semaphore plus the number of callers currently holding or waiting on it.
    /// The reference count is guarded by <see cref="_rotationLocksGate"/>.
    /// </summary>
    private sealed class KeyRotationLock
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int ReferenceCount { get; set; }
    }

    /// <inheritdoc/>
    public async Task<List<RotationResult>> RotateExpiringSoonAsync(
        int warningDays = 7,
        int? newExpirationDays = null)
    {
        if (warningDays <= 0)
        {
            throw new ValidationException("Warning days must be positive", nameof(warningDays), warningDays);
        }

        if (newExpirationDays.HasValue && newExpirationDays <= 0)
        {
            throw new ValidationException("Expiration days must be positive", nameof(newExpirationDays), newExpirationDays);
        }

        var threshold = DateTime.UtcNow.AddDays(warningDays);
        var expiringKeys = await _repository.GetKeysExpiringBeforeAsync(threshold);

        Log.ExpiringKeysFound(_logger, expiringKeys.Count, warningDays);

        var results = new List<RotationResult>(expiringKeys.Count);
        foreach (var key in expiringKeys)
        {
            var result = await RotateKeyAsync(key.Id, newExpirationDays);
            results.Add(result);
        }

        var succeeded = results.Count(r => r.Success);
        Log.RotationCompleted(_logger, succeeded, results.Count);

        return results;
    }
}
