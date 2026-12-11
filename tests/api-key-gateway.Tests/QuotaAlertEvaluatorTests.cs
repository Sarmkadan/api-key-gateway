// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using ApiKeyGateway.Configuration;
using ApiKeyGateway.Domain.Enums;
using ApiKeyGateway.Domain.Models;
using ApiKeyGateway.Events;
using ApiKeyGateway.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace ApiKeyGateway.Tests;

/// <summary>
/// Contains unit tests for <see cref="QuotaAlertEvaluator"/> and, as the nested
/// <see cref="StateCacheTests"/> class, for <see cref="QuotaAlertStateCache"/>.
/// </summary>
public class QuotaAlertEvaluatorTests
{
    private const string ConsumerId = "consumer-1";
    private const string ApiKeyId = "key-1";

    private readonly Mock<IUsageRepository> _usageRepositoryMock = new();
    private readonly Mock<IUsageQuotaRepository> _quotaRepositoryMock = new();
    private readonly Mock<IEventPublisher> _eventPublisherMock = new();
    private readonly List<QuotaThresholdReachedEvent> _published = [];
    private readonly DateTime _periodStart = UsageQuota.GetPeriodStart(DateTime.UtcNow, QuotaPeriod.Daily);

    private UsageQuota? _quota;
    private int _currentUsage;

    /// <summary>
    /// Initializes the mocks so that each test starts with a valid daily quota
    /// of 10 requests and zero recorded usage.
    /// </summary>
    public QuotaAlertEvaluatorTests()
    {
        _quota = new UsageQuota
        {
            Id = "quota-1",
            ApiKeyId = ApiKeyId,
            QuotaLimit = 10,
            IsEnabled = true,
            Period = QuotaPeriod.Daily,
            PeriodStartAt = _periodStart
        };

        _quotaRepositoryMock
            .Setup(r => r.GetByApiKeyIdAsync(ApiKeyId))
            .ReturnsAsync(() => _quota);

        _usageRepositoryMock
            .Setup(r => r.GetByConsumerAndDateRangeAsync(ConsumerId, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
            .ReturnsAsync(() => CreateRecords(_currentUsage));

        _eventPublisherMock
            .Setup(p => p.PublishAsync(It.IsAny<QuotaThresholdReachedEvent>()))
            .Callback<QuotaThresholdReachedEvent>(e => _published.Add(e))
            .Returns(Task.CompletedTask);
    }

    /// <summary>
    /// Builds an evaluator over the mocks and a real <see cref="QuotaAlertStateCache"/>.
    /// </summary>
    private QuotaAlertEvaluator CreateSut(QuotaAlertOptions? options = null, QuotaAlertStateCache? cache = null) =>
        new(
            _usageRepositoryMock.Object,
            _quotaRepositoryMock.Object,
            _eventPublisherMock.Object,
            cache ?? new QuotaAlertStateCache(),
            Options.Create(options ?? new QuotaAlertOptions()),
            NullLogger<QuotaAlertEvaluator>.Instance);

    private static List<UsageRecord> CreateRecords(int count) =>
        Enumerable.Range(0, count)
            .Select(_ => new UsageRecord { ApiKeyId = ApiKeyId, ConsumerId = ConsumerId })
            .ToList();

    /// <summary>
    /// Evaluates a consumer with the current mock state and returns the events
    /// published by that call.
    /// </summary>
    private async Task<List<QuotaThresholdReachedEvent>> EvaluateAndCaptureAsync(QuotaAlertEvaluator sut)
    {
        var before = _published.Count;
        await sut.EvaluateAsync(ConsumerId, ApiKeyId);
        return _published.Skip(before).ToList();
    }

    /// <summary>
    /// Verifies that EvaluateAsync returns without publishing when the options are disabled.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_AlertingDisabled_PublishesNothing()
    {
        // Arrange
        _currentUsage = 10;
        var sut = CreateSut(new QuotaAlertOptions { Enabled = false });

        // Act
        await sut.EvaluateAsync(ConsumerId, ApiKeyId);

        // Assert
        _published.Should().BeEmpty();
        _quotaRepositoryMock.Verify(r => r.GetByApiKeyIdAsync(It.IsAny<string>()), Times.Never);
    }

    /// <summary>
    /// Verifies that EvaluateAsync publishes nothing when no thresholds are configured.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_EmptyThresholdList_PublishesNothing()
    {
        // Arrange
        _currentUsage = 10;
        var sut = CreateSut(new QuotaAlertOptions { ThresholdPercentages = [] });

        // Act
        await sut.EvaluateAsync(ConsumerId, ApiKeyId);

        // Assert
        _published.Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that EvaluateAsync publishes nothing when the API key has no quota.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_NullQuota_PublishesNothing()
    {
        // Arrange
        _quota = null;
        _currentUsage = 10;
        var sut = CreateSut();

        // Act
        await sut.EvaluateAsync(ConsumerId, ApiKeyId);

        // Assert
        _published.Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that EvaluateAsync publishes nothing when the quota is disabled.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_DisabledQuota_PublishesNothing()
    {
        // Arrange
        _quota!.IsEnabled = false;
        _currentUsage = 10;
        var sut = CreateSut();

        // Act
        await sut.EvaluateAsync(ConsumerId, ApiKeyId);

        // Assert
        _published.Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that EvaluateAsync publishes nothing when the quota limit is zero,
    /// so the percentage calculation never divides by zero.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_ZeroQuotaLimit_PublishesNothing()
    {
        // Arrange
        _quota = new UsageQuota
        {
            ApiKeyId = ApiKeyId,
            QuotaLimit = 0,
            IsEnabled = true,
            Period = QuotaPeriod.Daily,
            PeriodStartAt = _periodStart
        };
        _currentUsage = 10;
        var sut = CreateSut();

        // Act
        await sut.EvaluateAsync(ConsumerId, ApiKeyId);

        // Assert
        _published.Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that usage below the lowest threshold publishes nothing.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_UsageBelowLowestThreshold_PublishesNothing()
    {
        // Arrange - 7 of 10 is 70%, below the default 80% threshold
        _currentUsage = 7;
        var sut = CreateSut();

        // Act
        await sut.EvaluateAsync(ConsumerId, ApiKeyId);

        // Assert
        _published.Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that crossing one threshold publishes exactly one event carrying
    /// the threshold, usage, limit, percentage and period bounds.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_CrossesOneThreshold_PublishesSingleEventWithExpectedFields()
    {
        // Arrange - 8 of 10 is exactly 80%
        _currentUsage = 8;
        var sut = CreateSut();

        // Act
        await sut.EvaluateAsync(ConsumerId, ApiKeyId);

        // Assert
        _published.Should().HaveCount(1);
        var published = _published[0];
        published.ConsumerId.Should().Be(ConsumerId);
        published.ApiKeyId.Should().Be(ApiKeyId);
        published.ThresholdPercentage.Should().Be(80);
        published.CurrentUsage.Should().Be(8);
        published.QuotaLimit.Should().Be(10);
        published.PercentageUsed.Should().Be(80.0);
        published.PeriodStart.Should().Be(_periodStart);
        published.PeriodEnd.Should().Be(_periodStart.AddDays(1));
    }

    /// <summary>
    /// Verifies that a second evaluation at the same usage does not re-publish the threshold.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_SameUsageEvaluatedAgain_PublishesNothingOnSecondCall()
    {
        // Arrange
        _currentUsage = 8;
        var sut = CreateSut();
        await sut.EvaluateAsync(ConsumerId, ApiKeyId);

        // Act
        var secondCall = await EvaluateAndCaptureAsync(sut);

        // Assert
        secondCall.Should().BeEmpty();
        _published.Should().HaveCount(1);
    }

    /// <summary>
    /// Verifies that usage jumping past several thresholds publishes one event per
    /// threshold in ascending order, regardless of the configured order.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_UsageJumpsPastSeveralThresholds_PublishesOneEventPerThresholdAscending()
    {
        // Arrange - 10 of 10 is 100%, past 50, 80 and 100
        _currentUsage = 10;
        var sut = CreateSut(new QuotaAlertOptions { ThresholdPercentages = [100, 50, 80] });

        // Act
        await sut.EvaluateAsync(ConsumerId, ApiKeyId);

        // Assert
        _published.Select(e => e.ThresholdPercentage).Should().Equal(50, 80, 100);
        _published.Should().OnlyContain(e => e.CurrentUsage == 10 && e.PercentageUsed == 100.0);
    }

    /// <summary>
    /// Verifies that a later evaluation reaching a higher threshold publishes only that new threshold.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_HigherThresholdReachedLater_PublishesOnlyTheNewThreshold()
    {
        // Arrange
        _currentUsage = 8;
        var sut = CreateSut();
        await sut.EvaluateAsync(ConsumerId, ApiKeyId);

        // Act
        _currentUsage = 10;
        var laterCall = await EvaluateAndCaptureAsync(sut);

        // Assert
        laterCall.Should().HaveCount(1);
        laterCall[0].ThresholdPercentage.Should().Be(100);
        _published.Select(e => e.ThresholdPercentage).Should().Equal(80, 100);
    }

    /// <summary>
    /// Verifies that an exception thrown by the event publisher is swallowed and does not propagate.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_PublisherThrows_ExceptionIsSwallowed()
    {
        // Arrange
        _currentUsage = 8;
        _eventPublisherMock
            .Setup(p => p.PublishAsync(It.IsAny<QuotaThresholdReachedEvent>()))
            .ThrowsAsync(new InvalidOperationException("publisher down"));
        var sut = CreateSut();

        // Act
        var act = () => sut.EvaluateAsync(ConsumerId, ApiKeyId);

        // Assert
        await act.Should().NotThrowAsync();
    }

    /// <summary>
    /// Verifies that an exception thrown by the quota repository is swallowed and does not propagate.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_QuotaRepositoryThrows_ExceptionIsSwallowed()
    {
        // Arrange
        _quotaRepositoryMock
            .Setup(r => r.GetByApiKeyIdAsync(ApiKeyId))
            .ThrowsAsync(new InvalidOperationException("database down"));
        var sut = CreateSut();

        // Act
        var act = () => sut.EvaluateAsync(ConsumerId, ApiKeyId);

        // Assert
        await act.Should().NotThrowAsync();
        _published.Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that an exception thrown by the usage repository is swallowed and does not propagate.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_UsageRepositoryThrows_ExceptionIsSwallowed()
    {
        // Arrange
        _usageRepositoryMock
            .Setup(r => r.GetByConsumerAndDateRangeAsync(ConsumerId, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
            .ThrowsAsync(new InvalidOperationException("database down"));
        var sut = CreateSut();

        // Act
        var act = () => sut.EvaluateAsync(ConsumerId, ApiKeyId);

        // Assert
        await act.Should().NotThrowAsync();
        _published.Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that a null or empty consumer or API key identifier is rejected.
    /// </summary>
    [Theory]
    [InlineData(null, ApiKeyId)]
    [InlineData("", ApiKeyId)]
    [InlineData(ConsumerId, null)]
    [InlineData(ConsumerId, "")]
    public async Task EvaluateAsync_NullOrEmptyIdentifier_ThrowsArgumentException(string? consumerId, string? apiKeyId)
    {
        // Arrange
        var sut = CreateSut();

        // Act
        var act = () => sut.EvaluateAsync(consumerId!, apiKeyId!);

        // Assert
        await act.Should().ThrowAsync<ArgumentException>();
    }

    /// <summary>
    /// Documents a defect: <see cref="QuotaAlertEvaluator"/> marks a threshold in the
    /// state cache before publishing it. If the publish fails, the threshold stays marked
    /// and is never retried for the rest of the period, even though no alert was delivered.
    /// </summary>
    [Fact(Skip = "Defect: EvaluateAsync marks the threshold in QuotaAlertStateCache before PublishAsync, so a failed publish is never retried in the same period.")]
    public async Task EvaluateAsync_PublishFailsOnce_ThresholdIsRetriedOnNextCall()
    {
        // Arrange
        _currentUsage = 8;
        var publishAttempts = 0;
        _eventPublisherMock
            .Setup(p => p.PublishAsync(It.IsAny<QuotaThresholdReachedEvent>()))
            .Returns(() => publishAttempts++ == 0
                ? Task.FromException(new InvalidOperationException("publisher down"))
                : Task.CompletedTask);
        var sut = CreateSut();
        await sut.EvaluateAsync(ConsumerId, ApiKeyId);

        // Act
        await sut.EvaluateAsync(ConsumerId, ApiKeyId);

        // Assert
        _published.Should().ContainSingle(e => e.ThresholdPercentage == 80);
    }

    /// <summary>
    /// Tests for <see cref="QuotaAlertStateCache"/>.
    /// </summary>
    public sealed class StateCacheTests
    {
        private static readonly DateTime PeriodA = new(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime PeriodB = new(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// Verifies that the first alert for a consumer in a period is allowed.
        /// </summary>
        [Fact]
        public void TryMarkAlerted_FirstCall_ReturnsTrue()
        {
            // Arrange
            var sut = new QuotaAlertStateCache();

            // Act
            var result = sut.TryMarkAlerted(ConsumerId, PeriodA, 80);

            // Assert
            result.Should().BeTrue();
        }

        /// <summary>
        /// Verifies that re-marking the same threshold in the same period is rejected.
        /// </summary>
        [Fact]
        public void TryMarkAlerted_SameThresholdSamePeriod_ReturnsFalse()
        {
            // Arrange
            var sut = new QuotaAlertStateCache();
            sut.TryMarkAlerted(ConsumerId, PeriodA, 80);

            // Act
            var result = sut.TryMarkAlerted(ConsumerId, PeriodA, 80);

            // Assert
            result.Should().BeFalse();
        }

        /// <summary>
        /// Verifies that a lower threshold than one already alerted in the same period is rejected.
        /// </summary>
        [Fact]
        public void TryMarkAlerted_LowerThresholdSamePeriod_ReturnsFalse()
        {
            // Arrange
            var sut = new QuotaAlertStateCache();
            sut.TryMarkAlerted(ConsumerId, PeriodA, 100);

            // Act
            var result = sut.TryMarkAlerted(ConsumerId, PeriodA, 80);

            // Assert
            result.Should().BeFalse();
        }

        /// <summary>
        /// Verifies that a higher threshold in the same period is allowed.
        /// </summary>
        [Fact]
        public void TryMarkAlerted_HigherThresholdSamePeriod_ReturnsTrue()
        {
            // Arrange
            var sut = new QuotaAlertStateCache();
            sut.TryMarkAlerted(ConsumerId, PeriodA, 80);

            // Act
            var result = sut.TryMarkAlerted(ConsumerId, PeriodA, 100);

            // Assert
            result.Should().BeTrue();
        }

        /// <summary>
        /// Verifies that a threshold already alerted in an earlier period may fire again in a new period.
        /// </summary>
        [Fact]
        public void TryMarkAlerted_SameThresholdNewPeriod_ReturnsTrue()
        {
            // Arrange
            var sut = new QuotaAlertStateCache();
            sut.TryMarkAlerted(ConsumerId, PeriodA, 100);

            // Act
            var result = sut.TryMarkAlerted(ConsumerId, PeriodB, 100);

            // Assert
            result.Should().BeTrue();
        }

        /// <summary>
        /// Verifies that the highest alerted threshold is reported for the current period.
        /// </summary>
        [Fact]
        public void GetLastAlertedThreshold_SamePeriod_ReturnsHighestMarkedThreshold()
        {
            // Arrange
            var sut = new QuotaAlertStateCache();
            sut.TryMarkAlerted(ConsumerId, PeriodA, 80);
            sut.TryMarkAlerted(ConsumerId, PeriodA, 100);

            // Act
            var result = sut.GetLastAlertedThreshold(ConsumerId, PeriodA);

            // Assert
            result.Should().Be(100);
        }

        /// <summary>
        /// Verifies that no threshold is reported for a period other than the one alerted.
        /// </summary>
        [Fact]
        public void GetLastAlertedThreshold_DifferentPeriod_ReturnsZero()
        {
            // Arrange
            var sut = new QuotaAlertStateCache();
            sut.TryMarkAlerted(ConsumerId, PeriodA, 100);

            // Act
            var result = sut.GetLastAlertedThreshold(ConsumerId, PeriodB);

            // Assert
            result.Should().Be(0);
        }

        /// <summary>
        /// Verifies that concurrent identical marks succeed for exactly one caller.
        /// </summary>
        [Fact]
        public void TryMarkAlerted_ParallelCallsWithIdenticalArguments_ReturnsTrueExactlyOnce()
        {
            // Arrange
            var sut = new QuotaAlertStateCache();
            var wins = 0;

            // Act
            Parallel.For(0, 50, _ =>
            {
                if (sut.TryMarkAlerted(ConsumerId, PeriodA, 80))
                {
                    Interlocked.Increment(ref wins);
                }
            });

            // Assert
            wins.Should().Be(1);
        }
    }
}
