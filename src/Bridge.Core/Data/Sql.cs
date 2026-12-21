using Microsoft.Data.Sqlite;

namespace Bridge.Core.Data;

/// <summary>Small ADO helper so call sites stay short and parameters are always bound.</summary>
public static class Sql
{
    public static SqliteCommand Cmd(SqliteConnection conn, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    public static int Exec(SqliteConnection conn, string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(conn, sql, args);
        return cmd.ExecuteNonQuery();
    }

    public static object? Scalar(SqliteConnection conn, string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(conn, sql, args);
        var value = cmd.ExecuteScalar();
        return value is DBNull ? null : value;
    }

    public static string? ScalarString(SqliteConnection conn, string sql, params (string, object?)[] args)
        => Scalar(conn, sql, args) as string;

    public static long ScalarLong(SqliteConnection conn, string sql, params (string, object?)[] args)
    {
        var v = Scalar(conn, sql, args);
        return v is null ? 0 : Convert.ToInt64(v);
    }

    public static List<T> Query<T>(SqliteConnection conn, string sql, Func<SqliteDataReader, T> map, params (string, object?)[] args)
    {
        using var cmd = Cmd(conn, sql, args);
        using var reader = cmd.ExecuteReader();
        var list = new List<T>();
        while (reader.Read()) list.Add(map(reader));
        return list;
    }

    public static string? GetStringOrNull(this SqliteDataReader r, string name)
    {
        var i = r.GetOrdinal(name);
        return r.IsDBNull(i) ? null : r.GetString(i);
    }

    public static long? GetLongOrNull(this SqliteDataReader r, string name)
    {
        var i = r.GetOrdinal(name);
        return r.IsDBNull(i) ? null : r.GetInt64(i);
    }

    public static int GetIntOrZero(this SqliteDataReader r, string name)
    {
        var i = r.GetOrdinal(name);
        return r.IsDBNull(i) ? 0 : r.GetInt32(i);
    }

    public static bool GetBool(this SqliteDataReader r, string name) => GetIntOrZero(r, name) != 0;
}
