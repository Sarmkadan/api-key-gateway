// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using ApiKeyGateway.Domain.Enums;
using ApiKeyGateway.Domain.Exceptions;
using ApiKeyGateway.Repositories;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using IDbConnection = ApiKeyGateway.Data.IDbConnection;

namespace ApiKeyGateway.Tests;

public class RateLimitRepositoryTests
{
    private static readonly DateTime CreatedAt = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task GetByApiKeyIdAsync_OpenFails_ThrowsDataAccessExceptionWithInnerException()
    {
        // Arrange
        var connection = CreateConnection(() => new DataTable().CreateDataReader());
        connection.Setup(c => c.OpenAsync())
            .ThrowsAsync(new InvalidOperationException("connection refused"));
        var sut = new RateLimitRepository(connection.Object, NullLogger<RateLimitRepository>.Instance);

        // Act
        var act = () => sut.GetByApiKeyIdAsync("key-1");

        // Assert
        var exception = await act.Should().ThrowAsync<DataAccessException>();
        exception.Which.Operation.Should().Be("SELECT");
        exception.Which.Entity.Should().Be("RateLimit");
        exception.Which.InnerException.Should().BeOfType<InvalidOperationException>();
        connection.Verify(c => c.CloseAsync(), Times.Once);
    }

    [Fact]
    public async Task GetByApiKeyIdAsync_DbNullCounters_FallsBackToDefaults()
    {
        // Arrange
        var table = CreateRateLimitTable();
        table.Rows.Add(
            "rl-1",
            "key-1",
            DBNull.Value,
            (int)RateLimitUnit.Hour,
            true,
            CreatedAt,
            DBNull.Value,
            DBNull.Value);
        var connection = CreateConnection(() => table.CreateDataReader());
        var sut = new RateLimitRepository(connection.Object, NullLogger<RateLimitRepository>.Instance);

        // Act
        var rateLimit = await sut.GetByApiKeyIdAsync("key-1");

        // Assert
        rateLimit.Should().NotBeNull();
        rateLimit!.RequestsPerUnit.Should().Be(1000);
        rateLimit.CurrentRequestCount.Should().Be(0);
        rateLimit.Unit.Should().Be(RateLimitUnit.Hour);
        connection.Verify(c => c.CloseAsync(), Times.Once);
    }

    private static Mock<IDbConnection> CreateConnection(Func<DbDataReader> readerFactory)
    {
        var connection = new Mock<IDbConnection>();
        connection.Setup(c => c.CreateCommand())
            .Returns(() => new FakeDbCommand(readerFactory));
        connection.Setup(c => c.CreateParameter())
            .Returns(() => new Mock<DbParameter>().Object);
        return connection;
    }

    private static DataTable CreateRateLimitTable()
    {
        var table = new DataTable();
        table.Columns.Add("Id", typeof(string));
        table.Columns.Add("ApiKeyId", typeof(string));
        table.Columns.Add("RequestsPerUnit", typeof(int));
        table.Columns.Add("Unit", typeof(int));
        table.Columns.Add("IsEnabled", typeof(bool));
        table.Columns.Add("CreatedAt", typeof(DateTime));
        table.Columns.Add("LastResetAt", typeof(DateTime));
        table.Columns.Add("CurrentRequestCount", typeof(int));
        return table;
    }

    /// <summary>
    /// Minimal command double: every execution path returns a reader from the supplied factory.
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
