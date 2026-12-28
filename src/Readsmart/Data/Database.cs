using Microsoft.Data.Sqlite;

namespace Readsmart.Data;

/// <summary>
/// The one SQLite file: connections, the single writer, and the schema.
/// </summary>
/// <remarks>
/// WAL lets readers run while a sync writes. SQLite allows one writer at a time, so writes
/// queue here instead of failing with <c>SQLITE_BUSY</c>.
/// </remarks>
public sealed class Database : IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writer = new(1, 1);

    public string Path { get; }

    public Database(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            ForeignKeys = true,
            DefaultTimeout = 30,
        }.ToString();

        using var connection = Open();
        Execute(connection, "PRAGMA journal_mode = WAL");
        Schema.Migrate(connection);
    }

    /// <summary>
    /// Reads the file straight through, which leaves it in the system's cache. SQLite reads a
    /// page at a time, and on network storage a cold index that way takes over a minute.
    /// </summary>
    /// <remarks>
    /// Only before anything in this process opens the database. Closing any handle to the file
    /// drops SQLite's locks on it, and another process, such as <c>eval</c>, could then clear
    /// away a log that is still in use.
    /// </remarks>
    public static long ReadAhead(string path)
    {
        var total = 0L;
        var buffer = new byte[1 << 20];
        foreach (var file in new[] { path, path + "-wal" }.Where(File.Exists))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            while (stream.Read(buffer) is var read and > 0) total += read;
        }

        return total;
    }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        // NORMAL is durable across an app crash in WAL mode; only power loss can drop the
        // last commits, and all of those can be synced again.
        Execute(connection, "PRAGMA synchronous = NORMAL; PRAGMA temp_store = MEMORY");
        return connection;
    }

    public T Read<T>(Func<SqliteConnection, T> query)
    {
        using var connection = Open();
        return query(connection);
    }

    /// <summary>Runs <paramref name="work"/> in one transaction, after any write already going.</summary>
    public async Task<T> WriteAsync<T>(Func<SqliteConnection, T> work, CancellationToken ct = default)
    {
        await _writer.WaitAsync(ct);
        try
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var result = work(connection);
            transaction.Commit();
            return result;
        }
        finally
        {
            _writer.Release();
        }
    }

    public Task WriteAsync(Action<SqliteConnection> work, CancellationToken ct = default) =>
        WriteAsync(connection =>
        {
            work(connection);
            return true;
        }, ct);

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearPool(new SqliteConnection(_connectionString));
        _writer.Dispose();
    }
}

/// <summary>Small helpers so queries read as SQL, not as parameter plumbing.</summary>
public static class Sql
{
    public static SqliteCommand Command(this SqliteConnection connection, string sql, params (string Name, object? Value)[] args)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in args)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    public static int Run(this SqliteConnection connection, string sql, params (string Name, object? Value)[] args)
    {
        using var command = connection.Command(sql, args);
        return command.ExecuteNonQuery();
    }

    public static T? Scalar<T>(this SqliteConnection connection, string sql, params (string Name, object? Value)[] args)
    {
        using var command = connection.Command(sql, args);
        var value = command.ExecuteScalar();
        if (value is null or DBNull) return default;
        return (T)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }

    public static List<T> Query<T>(this SqliteConnection connection, string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args)
    {
        using var command = connection.Command(sql, args);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
        {
            rows.Add(map(reader));
        }

        return rows;
    }

    public static string? Text(this SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
    public static int? Int(this SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetInt32(i);
    public static double? Real(this SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetDouble(i);
}
