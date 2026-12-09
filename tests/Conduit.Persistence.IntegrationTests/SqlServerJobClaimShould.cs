using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using AwesomeAssertions;
using Conduit.Jobs.Configuration;
using Conduit.Jobs.Persistence;
using Conduit.Persistence.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Conduit.Persistence.IntegrationTests;

/// <summary>
/// The scheduler's claim against a run another session is materializing. On a DMS host at start, when every run-at-start
/// schedule materializes its run and claims at once, the claim was chosen as a deadlock victim against the materializing
/// insert and against a second claim: SQL Server had compiled a plan that read the table for the <c>UPDATE</c> first, through
/// <c>ux_conduit_job_runs_jobkey</c>, with no <c>READPAST</c>, and evaluated the <c>READPAST</c> read once per row; that first
/// read waited on a row another session held while holding locks of its own. The claim must take only the rows its
/// <c>READPAST</c> read found, so no plan of it waits on a row another session holds.
/// </summary>
[TestClass]
public sealed class SqlServerJobClaimShould
{
    // The scheduler's batch.
    private const int BatchSize = 32;

    // A minute ahead of the server's clock: a run is claimed only once its CreatedAt, which the server stamps, is past.
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow.AddMinutes(1);

    [TestInitialize]
    public void TestInitialize()
    {
        if (!SqlServerContainer.IsAvailable)
        {
            Assert.Inconclusive("SqlServerJobClaimShould: SQL Server container not available.");
        }
    }

    [TestMethod]
    public async Task ClaimTheDueRunsWithoutWaitingOnARunAnotherSessionIsMaterializing()
    {
        // Arrange: due runs, and the plan shape the DMS host's server chose, pinned by a plan guide on the claim's own text:
        // the tables in written order, nested loops (a claim with one read of the table has no join for it to reorder).
        var connectionString = await CreateDatabaseAsync();
        var store = new DbJobStore(
            new SqlServerConduitConnectionFactory(connectionString), new SqlServerDialect(), Options.Create(new JobsOptions()));
        await store.EnsureTablesExistAsync(CancellationToken.None);
        for (var i = 0; i < 15; i++)
        {
            (await store.TryMaterializeAsync(NewRun($"run-{i:D2}", Now.AddMinutes(-1)), CancellationToken.None)).Should().BeTrue();
        }

        await PinTheHostsPlanAsync(connectionString);

        // Another schedule's run, inserted by a transaction still open, as a materialize inside a schedule's transaction is.
        await using var materializer = new SqlConnection(connectionString);
        await materializer.OpenAsync();
        await using var open = (SqlTransaction)await materializer.BeginTransactionAsync();
        await using (var insert = materializer.CreateCommand())
        {
            insert.Transaction = open;
            insert.CommandText =
                "INSERT INTO conduit_job_runs (JobKey, ScheduleName, Occurrence, MessageType, Payload, RunAt, Status, AttemptCount, CancellationRequested) " +
                "VALUES (N'later', N'nightly', NULL, N'NoopJob', N'{}', @RunAt, 0, 0, 0)";
            insert.Parameters.AddWithValue("@RunAt", Now.AddHours(1).UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            (await insert.ExecuteNonQueryAsync()).Should().Be(1);
        }

        // Act: the claim statement runs while that insert is uncommitted. The statement alone, as DbJobStore sends and binds
        // it: every deadlock SQL Server reported named it; the store's later statements (the start time, the read-back by
        // token) read by a token no index holds and wait out an uncommitted row.
        var claim = ClaimAsync(connectionString);
        var finished = await Task.WhenAny(claim, Task.Delay(TimeSpan.FromSeconds(10)));
        await open.CommitAsync();

        // Assert
        finished.Should().BeSameAs(claim, "the claim takes the rows its READPAST read found and never waits on another session's row");
        (await claim).Should().Be(15, "every due run is claimed in the same pass");
    }

    /// <summary>The dialect's claim, its parameters added in DbJobStore's order and by value, as it binds them.</summary>
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The dialect's own claim statement, parameterized; no user input.")]
    private static async Task<int> ClaimAsync(string connectionString)
    {
        static string Timestamp(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = new SqlServerDialect().BuildClaimPendingSql(JobRunsTableSchema.Default);
        command.Parameters.AddWithValue("@ClaimToken", Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("@ClaimedAt", Timestamp(Now));
        command.Parameters.AddWithValue("@GraceCutoff", Timestamp(Now));
        command.Parameters.AddWithValue("@Now", Timestamp(Now));
        command.Parameters.AddWithValue("@ClaimCutoff", Timestamp(Now - new JobsOptions().ClaimTimeout));
        command.Parameters.AddWithValue("@BatchSize", BatchSize);
        command.Parameters.AddWithValue("@PendingStatus", (int)JobRunStatus.Pending);
        command.Parameters.AddWithValue("@ClaimingStatus", (int)JobRunStatus.Claiming);
        return await command.ExecuteNonQueryAsync();
    }

    private static JobRun NewRun(string jobKey, DateTimeOffset runAt) => new()
    {
        JobKey = jobKey,
        ScheduleName = "nightly",
        Occurrence = runAt,
        MessageType = "NoopJob",
        Payload = "{}",
        RunAt = runAt,
        Status = JobRunStatus.Pending,
    };

    /// <summary>
    /// A plan guide on the claim's text as SqlClient sends it (its parameters as the store binds them: a 32-character token,
    /// 28-character timestamps): <c>OPTION (FORCE ORDER, LOOP JOIN)</c>.
    /// </summary>
    private static async Task PinTheHostsPlanAsync(string connectionString)
    {
        var batch = new SqlServerDialect().BuildClaimPendingSql(JobRunsTableSchema.Default);
        // The batch's second statement: what follows the isolation level's SET.
        var statement = batch[(batch.IndexOf(';', StringComparison.Ordinal) + 1)..].TrimStart('\r', '\n');
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var guide = connection.CreateCommand();
        guide.CommandText = "EXEC sp_create_plan_guide @name = N'host_claim_plan', @stmt = @stmt, @type = N'SQL', @module_or_batch = @batch, @params = @params, @hints = N'OPTION (FORCE ORDER, LOOP JOIN)'";
        guide.Parameters.AddWithValue("@stmt", statement);
        guide.Parameters.AddWithValue("@batch", batch);
        guide.Parameters.AddWithValue(
            "@params",
            "@ClaimToken nvarchar(32),@ClaimedAt nvarchar(28),@GraceCutoff nvarchar(28),@Now nvarchar(28),@ClaimCutoff nvarchar(28),@BatchSize int,@PendingStatus int,@ClaimingStatus int");
        await guide.ExecuteNonQueryAsync();
    }

    // CA2100: the database name is a GUID generated in-test, never user input.
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Database name is a GUID generated in-test, not user input.")]
    private static async Task<string> CreateDatabaseAsync()
    {
        var databaseName = $"job_claim_{Guid.NewGuid():N}";
        await using (var admin = new SqlConnection(SqlServerContainer.BaseConnectionString))
        {
            await admin.OpenAsync();
            await using var command = admin.CreateCommand();
            command.CommandText = $"CREATE DATABASE [{databaseName}];";
            await command.ExecuteNonQueryAsync();
        }

        return new SqlConnectionStringBuilder(SqlServerContainer.BaseConnectionString) { InitialCatalog = databaseName }.ConnectionString;
    }
}
