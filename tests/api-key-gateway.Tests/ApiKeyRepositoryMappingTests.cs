// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using ApiKeyGateway.Domain.Enums;
using ApiKeyGateway.Repositories;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using IDbConnection = ApiKeyGateway.Data.IDbConnection;

namespace ApiKeyGateway.Tests;

public class ApiKeyRepositoryMappingTests
{
    private static readonly DateTime DisabledAt = new(2026, 11, 1, 9, 30, 0, DateTimeKind.Utc);

    [Fact]
    public async Task GetByHashAsync_RowWithOptionalColumns_MapsIpWhitelistScopesRequestCountAndDisabledAt()
    {
        // Arrange
        var table = CreateApiKeyTable();
        AddRow(table,
            status: (int)ApiKeyStatus.Disabled,
            disabledAt: DisabledAt,
            description: "CI pipeline key",
            requestCount: 42,
            ipWhitelist: "10.0.0.1,10.0.0.2",
            allowedScopes: "/api/metrics");
        var (sut, _) = CreateRepository(table);

        // Act
        var apiKey = await sut.GetByHashAsync("hash-1");

        // Assert
        apiKey.Should().NotBeNull();
        apiKey!.Status.Should().Be(ApiKeyStatus.Disabled);
        apiKey.DisabledAt.Should().Be(DisabledAt);
        apiKey.Description.Should().Be("CI pipeline key");
        apiKey.RequestCount.Should().Be(42);
        apiKey.IpWhitelist.Should().Be("10.0.0.1,10.0.0.2");
        apiKey.AllowedScopes.Should().Be("/api/metrics");
        apiKey.IsIpAllowed("10.0.0.2").Should().BeTrue();
        apiKey.IsIpAllowed("10.0.0.3").Should().BeFalse();
        apiKey.IsScopeAllowed("/api/metrics/cpu").Should().BeTrue();
        apiKey.IsScopeAllowed("/api/admin").Should().BeFalse();
    }

    [Fact]
    public async Task GetByIdAsync_NullOptionalColumns_MapsToNullOrZero()
    {
        // Arrange
        var table = CreateApiKeyTable();
        AddRow(table,
            status: (int)ApiKeyStatus.Active,
            disabledAt: DBNull.Value,
            description: DBNull.Value,
            requestCount: DBNull.Value,
            ipWhitelist: DBNull.Value,
            allowedScopes: DBNull.Value);
        var (sut, _) = CreateRepository(table);

        // Act
        var apiKey = await sut.GetByIdAsync("key-1");

        // Assert
        apiKey.Should().NotBeNull();
        apiKey!.DisabledAt.Should().BeNull();
        apiKey.Description.Should().BeNull();
        apiKey.RequestCount.Should().Be(0);
        apiKey.IpWhitelist.Should().BeNull();
        apiKey.AllowedScopes.Should().BeNull();
        apiKey.IsIpAllowed("203.0.113.7").Should().BeTrue();
        apiKey.IsScopeAllowed("/api/anything").Should().BeTrue();
    }

    [Fact]
    public async Task GetByHashAsync_RowFound_ClosesConnection()
    {
        // Arrange
        var table = CreateApiKeyTable();
        AddRow(table, status: (int)ApiKeyStatus.Active);
        var (sut, connection) = CreateRepository(table);

        // Act
        await sut.GetByHashAsync("hash-1");

        // Assert
        connection.Verify(c => c.CloseAsync(), Times.Once);
    }

    [Fact]
    public async Task GetByHashAsync_NoRow_ClosesConnection()
    {
        // Arrange
        var table = CreateApiKeyTable();
        var (sut, connection) = CreateRepository(table);

        // Act
        var apiKey = await sut.GetByHashAsync("missing-hash");

        // Assert
        apiKey.Should().BeNull();
        connection.Verify(c => c.CloseAsync(), Times.Once);
    }

    private static (ApiKeyRepository Repository, Mock<IDbConnection> Connection) CreateRepository(DataTable table)
    {
        var connection = new Mock<IDbConnection>();
        connection.Setup(c => c.CreateCommand())
            .Returns(() => new FakeDbCommand(() => table.CreateDataReader()));
        connection.Setup(c => c.CreateParameter())
            .Returns(() => new Mock<DbParameter>().Object);

        var repository = new ApiKeyRepository(connection.Object, NullLogger<ApiKeyRepository>.Instance);
        return (repository, connection);
    }

    private static DataTable CreateApiKeyTable()
    {
        var table = new DataTable();
        table.Columns.Add("Id", typeof(string));
        table.Columns.Add("ConsumerId", typeof(string));
        table.Columns.Add("Name", typeof(string));
        table.Columns.Add("KeyHash", typeof(string));
        table.Columns.Add("Prefix", typeof(string));
        table.Columns.Add("Status", typeof(int));
        table.Columns.Add("CreatedAt", typeof(DateTime));
        table.Columns.Add("ExpiresAt", typeof(DateTime));
        table.Columns.Add("LastUsedAt", typeof(DateTime));
        table.Columns.Add("DisabledAt", typeof(DateTime));
        table.Columns.Add("Description", typeof(string));
        table.Columns.Add("RequestCount", typeof(int));
        table.Columns.Add("IpWhitelist", typeof(string));
        table.Columns.Add("AllowedScopes", typeof(string));
        return table;
    }

    private static void AddRow(
        DataTable table,
        int status,
        object? disabledAt = null,
        object? description = null,
        object? requestCount = null,
        object? ipWhitelist = null,
        object? allowedScopes = null)
    {
        table.Rows.Add(
            "key-1",
            "consumer-1",
            "Test key",
            "hash-1",
            "abcd1234",
            status,
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            DBNull.Value,
            DBNull.Value,
            disabledAt ?? DBNull.Value,
            description ?? DBNull.Value,
            requestCount ?? 0,
            ipWhitelist ?? DBNull.Value,
            allowedScopes ?? DBNull.Value);
    }

    /// <summary>
    /// Minimal command double: every execution path returns a reader over an in-memory table.
    /// Parameters are accepted and ignored; the SQL text is not interpreted.
    /// </summary>
    private sealed class FakeDbCommand : DbCommand
    {
        private readonly Func<DbDataReader> _readerFactory;
        private readonly DbParameterCollection _parameters = new Mock<DbParameterCollection>().Object;

        public FakeDbCommand(Func<DbDataReader> readerFactory)
        {
            _readerFactory = readerFactory;
        }

        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }

        public override int ExecuteNonQuery() => 0;

        public override object? ExecuteScalar() => null;

        public override void Prepare() { }

        protected override DbParameter CreateDbParameter() => new Mock<DbParameter>().Object;

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => _readerFactory();

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(
            CommandBehavior behavior,
            CancellationToken cancellationToken) => Task.FromResult(_readerFactory());
    }
}
