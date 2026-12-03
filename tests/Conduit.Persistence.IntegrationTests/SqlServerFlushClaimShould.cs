using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using Conduit.Durability.Outbox;
using Conduit.Durability.Persistence.Outbox;
using Conduit.Persistence.SqlServer;
using Microsoft.Data.SqlClient;

namespace Conduit.Persistence.IntegrationTests;

/// <summary>
/// The flush's claim by message id against another session's momentary lock on the row. A relay sweep reads every
/// Pending row it finds through its index with an update lock while it checks the row's grace period, and so does a
/// concurrent flush that scans the table for its own rows; a lock taken that way is held for as long as that statement
/// takes to evaluate the row. The flush claims only rows its own command has just committed, so it waits that lock out
/// rather than skip the row: a skipped row is left for the relay, which delivers it no sooner than its grace period.
/// </summary>
[TestClass]
public sealed class SqlServerFlushClaimShould
{
    [TestInitialize]
    public void TestInitialize()
    {
        if (!SqlServerContainer.IsAvailable)
        {
            Assert.Inconclusive("SqlServerFlushClaimShould: SQL Server container not available.");
        }
    }

    [TestMethod]
    public async Task ClaimARowAnotherSessionHoldsOnceItIsReleased()
    {
        // Arrange
        var connectionString = await CreateDatabaseAsync();
        var factory = new SqlServerConduitConnectionFactory(connectionString);
        var store = new DbConnectionOutboxStore(factory, new SqlServerDialect());
        await store.EnsureTableExistsAsync(CancellationToken.None);
        // Another command's row first: with a second row in the table SQL Server reads the claim's rows through its
        // READPAST scan (measured on SQL Server 2022 CU26); a table holding one row alone takes a plan that waits anyway.
        await SaveEntryAsync(factory, store, "m0");
        await SaveEntryAsync(factory, store, "m1");

        // The sweep's hold: an update lock on the row in the table itself, as its grace-period check takes one.
        await using var sweep = new SqlConnection(connectionString);
        await sweep.OpenAsync();
        await using var hold = (SqlTransaction)await sweep.BeginTransactionAsync();
        await using (var read = sweep.CreateCommand())
        {
            read.Transaction = hold;
            read.CommandText = "SELECT Id, CreatedAt FROM conduit_outbox WITH (UPDLOCK, ROWLOCK, INDEX(1)) WHERE MessageId = N'm1'";
            (await read.ExecuteScalarAsync()).Should().NotBeNull("the sweep holds the row");
        }

        // Act: the claim starts while the row is held, and the hold ends a moment later
        var claim = store.ClaimByMessageIdsAsync(["m1"], CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        await hold.CommitAsync();
        var claimed = await claim.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        claimed.Select(entry => entry.MessageId).Should().Equal(["m1"], "a row merely held for a moment is the flush's to claim, not the relay's");
    }

    [TestMethod]
    public async Task LeaveARowTheRelayHasClaimed()
    {
        // Arrange
        var connectionString = await CreateDatabaseAsync();
        var factory = new SqlServerConduitConnectionFactory(connectionString);
        var store = new DbConnectionOutboxStore(factory, new SqlServerDialect());
        await store.EnsureTableExistsAsync(CancellationToken.None);
        await SaveEntryAsync(factory, store, "m1");
        (await store.ClaimPendingAsync(10, TimeSpan.Zero, CancellationToken.None)).Should().ContainSingle("the relay claims it first");

        // Act
        var claimed = await store.ClaimByMessageIdsAsync(["m1"], CancellationToken.None);

        // Assert
        claimed.Should().BeEmpty("the relay owns the row it claimed, so the flush never delivers it a second time");
    }

    // CA2100: the database name is a GUID generated in-test, never user input.
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Database name is a GUID generated in-test, not user input.")]
    private static async Task<string> CreateDatabaseAsync()
    {
        var databaseName = $"flush_claim_{Guid.NewGuid():N}";
        await using (var admin = new SqlConnection(SqlServerContainer.BaseConnectionString))
        {
            await admin.OpenAsync();
            await using var command = admin.CreateCommand();
            command.CommandText = $"CREATE DATABASE [{databaseName}];";
            await command.ExecuteNonQueryAsync();
        }

        return new SqlConnectionStringBuilder(SqlServerContainer.BaseConnectionString) { InitialCatalog = databaseName }.ConnectionString;
    }

    private static async Task SaveEntryAsync(SqlServerConduitConnectionFactory factory, DbConnectionOutboxStore store, string messageId)
    {
        await using var connection = await factory.CreateConnectionAsync(CancellationToken.None);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken.None);
        await store.SaveAsync(
            [
                new OutboxEntry
                {
                    MessageId = messageId,
                    ConversationId = "conv-1",
                    Type = "Test.Event",
                    Payload = "{}",
                    CreatedAt = DateTime.UtcNow,
                },
            ],
            transaction,
            CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
    }
}
