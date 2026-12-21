using Microsoft.Data.Sqlite;

namespace Bridge.Core.Data;

/// <summary>Owns the SQLite file, connection policy and schema migrations.</summary>
public sealed class BridgeDatabase : IDisposable
{
    private readonly string _connectionString;
    public string DatabasePath { get; }

    public BridgeDatabase(string databasePath)
    {
        DatabasePath = databasePath;
        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
            DefaultTimeout = 15
        }.ToString();
    }

    public SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=10000; PRAGMA synchronous=NORMAL;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    public int GetUserVersion()
    {
        using var conn = Open();
        return (int)Sql.ScalarLong(conn, "PRAGMA user_version;");
    }

    /// <summary>Applies every pending migration in order, each in its own transaction.</summary>
    public int Migrate(Action<string>? log = null)
    {
        using var conn = Open();
        var current = (int)Sql.ScalarLong(conn, "PRAGMA user_version;");
        foreach (var migration in Migrations.All.Where(m => m.Version > current).OrderBy(m => m.Version))
        {
            using var tx = conn.BeginTransaction();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = migration.Sql;
                cmd.ExecuteNonQuery();
            }
            using (var version = conn.CreateCommand())
            {
                version.Transaction = tx;
                version.CommandText = "PRAGMA user_version = " + migration.Version + ";";
                version.ExecuteNonQuery();
            }
            tx.Commit();
            log?.Invoke($"migration {migration.Version} ({migration.Name}) applied");
            current = migration.Version;
        }
        return current;
    }

    public void Dispose() => SqliteConnection.ClearAllPools();
}
