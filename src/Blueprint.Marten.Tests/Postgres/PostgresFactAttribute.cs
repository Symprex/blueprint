namespace Blueprint.Marten.Tests.Postgres;

/// <summary>
/// A fact that needs a real PostgreSQL database: the one <see cref="ConnectionStringVariable"/> names, or else the dev
/// database <c>dev/docker-compose.yml</c> runs.
/// </summary>
/// <remarks>
/// <para>
/// This is how this repository marks a test that needs a database. It follows Signature365's test fixtures: with no
/// variable set it connects to the checked-in dev database (<see cref="DevConnectionString"/>), and when that is not
/// running the test fails rather than skipping, so a run that never touched a database cannot pass for one that did.
/// Start it with <c>docker compose -f dev/docker-compose.yml up -d --wait</c>. CI starts its own PostgreSQL and sets the
/// variable.
/// </para>
/// <para>
/// Each test works in a schema of its own, which <c>PostgresTestStore</c> drops when it is disposed, so the database may
/// be shared with anything else. (A <c>cref</c> would not resolve where this file alone is linked into another project.)
/// </para>
/// </remarks>
public sealed class PostgresFactAttribute : Xunit.FactAttribute
{
    /// <summary>
    /// The environment variable that overrides <see cref="DevConnectionString"/>, for a database somewhere else.
    /// </summary>
    public const string ConnectionStringVariable = "BLUEPRINT_TEST_POSTGRES";

    /// <summary>
    /// The connection string of the database <c>dev/docker-compose.yml</c> runs. The credentials are checked-in dev
    /// values, not secrets.
    /// </summary>
    public const string DevConnectionString =
        "Host=localhost;Port=5433;Database=blueprint_source_gen_tests;Username=blueprint;Password=blueprint_password";

    /// <summary>
    /// The command that starts the dev database, for failure messages.
    /// </summary>
    public const string StartCommand = "docker compose -f dev/docker-compose.yml up -d --wait";

    /// <summary>
    /// Gets the connection string <see cref="ConnectionStringVariable"/> holds, or <see cref="DevConnectionString"/>
    /// when it is not set.
    /// </summary>
    public static string ConnectionString
    {
        get
        {
            var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable);

            return string.IsNullOrWhiteSpace(connectionString) ? DevConnectionString : connectionString;
        }
    }

    /// <summary>
    /// Opens a connection to <see cref="ConnectionString"/>, turning a failure to reach any server into one that says
    /// how to start the dev database rather than a bare socket error. It lives here, in the one file every project with
    /// these tests links, so each of their fixtures gives the same message.
    /// </summary>
    /// <returns>The open connection, which the caller must dispose.</returns>
    public static async Task<Npgsql.NpgsqlConnection> OpenConnectionAsync()
    {
        var connection = new Npgsql.NpgsqlConnection(ConnectionString);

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
                $"Could not connect to PostgreSQL. Start the dev database with `{StartCommand}`, or set " +
                $"{ConnectionStringVariable} to the connection string of another.",
                e);
        }
    }
}
