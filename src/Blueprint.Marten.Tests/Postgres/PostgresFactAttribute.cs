using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using Testcontainers.PostgreSql;

namespace Blueprint.Marten.Tests.Postgres;

/// <summary>
/// A fact that needs a real PostgreSQL database: the one <see cref="ConnectionStringVariable"/> names, or else one the
/// test process starts in a Docker container.
/// </summary>
/// <remarks>
/// <para>
/// This is how this repository marks a test that needs a database. With no variable set, the first test in a process
/// that asks for <see cref="GetConnectionStringAsync"/> starts a throwaway <c>postgres:17</c> container with
/// Testcontainers, and every later test in that process shares it; Testcontainers' Ryuk container removes it when the
/// process exits. When Docker is not running the test fails rather than skipping, so a run that never touched a
/// database cannot pass for one that did. CI cannot run Linux containers on its Windows runner, so it starts the
/// runner's own PostgreSQL and sets the variable, as can anyone with a database of their own.
/// </para>
/// <para>
/// Each test works in a schema of its own, which <c>PostgresTestStore</c> drops when it is disposed, so the database may
/// be shared with anything else. (A <c>cref</c> would not resolve where this file alone is linked into another project.)
/// </para>
/// </remarks>
public sealed class PostgresFactAttribute : Xunit.FactAttribute
{
    /// <summary>
    /// The environment variable that names an existing database to use instead of starting a container.
    /// </summary>
    public const string ConnectionStringVariable = "BLUEPRINT_TEST_POSTGRES";

    /// <summary>
    /// The image of the container started when <see cref="ConnectionStringVariable"/> is not set.
    /// </summary>
    public const string Image = "postgres:17";

    // One database per test process, resolved once: a start that fails fails every test the same way, quickly, rather
    // than each one waiting on Docker again.
    private static readonly Lazy<Task<string>> ConnectionString = new(ResolveConnectionStringAsync, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Gets the connection string <see cref="ConnectionStringVariable"/> holds or, when it is not set, that of the
    /// container this process starts on the first call.
    /// </summary>
    /// <returns>The connection string.</returns>
    public static Task<string> GetConnectionStringAsync()
    {
        return ConnectionString.Value;
    }

    /// <summary>
    /// Opens a connection to the database <see cref="GetConnectionStringAsync"/> gives, turning a failure to reach any
    /// server into one that says what to do rather than a bare socket error. It lives here, in the one file every project
    /// with these tests links, so each of their fixtures gives the same message.
    /// </summary>
    /// <returns>The open connection, which the caller must dispose.</returns>
    public static async Task<Npgsql.NpgsqlConnection> OpenConnectionAsync()
    {
        var connection = new Npgsql.NpgsqlConnection(await GetConnectionStringAsync());

        try
        {
            await connection.OpenAsync();

            return connection;
        }
        catch (Npgsql.NpgsqlException e) when (e is not Npgsql.PostgresException)
        {
            // No server answered, as opposed to one that refused the login or the SQL.
            await connection.DisposeAsync();

            throw new InvalidOperationException(
                IsVariableSet(out _)
                    ? $"Could not connect to the PostgreSQL database {ConnectionStringVariable} names. Check that it is running, or unset {ConnectionStringVariable} to have the tests start one in Docker."
                    : "Could not connect to the PostgreSQL container the tests started.",
                e);
        }
    }

    private static bool IsVariableSet(out string connectionString)
    {
        connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable) ?? string.Empty;

        return !string.IsNullOrWhiteSpace(connectionString);
    }

    private static async Task<string> ResolveConnectionStringAsync()
    {
        if (IsVariableSet(out var connectionString))
        {
            return connectionString;
        }

        try
        {
            // Not WithReuse: it is experimental, it opts the container out of Ryuk's clean-up, and Testcontainers
            // publishes the port on every interface, so a reused container would stay exposed between runs.
            var container = new PostgreSqlBuilder(Image)
                .WithCommand(new OverwriteEnumerable<string>(["-c", "fsync=off", "-c", "full_page_writes=off", "-c", "synchronous_commit=off"]))
                .Build();

            await container.StartAsync();

            return container.GetConnectionString();
        }
        catch (DockerUnavailableException e)
        {
            throw new InvalidOperationException(
                "The [PostgresFact] tests start PostgreSQL in Docker, and Docker is not running or cannot be reached. " +
                $"Start Docker, or set {ConnectionStringVariable} to the connection string of a PostgreSQL database to use instead.",
                e);
        }
    }
}
