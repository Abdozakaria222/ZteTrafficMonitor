using Microsoft.Data.Sqlite;

namespace ZteTrafficMonitor.Data;

/// <summary>
/// Tiny helpers around Microsoft.Data.Sqlite. Parameters are positional: $p0, $p1, ...
/// Values are always passed as parameters (never concatenated into SQL).
/// </summary>
internal static class Sql
{
    public static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, object?[] args)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = transaction;
        for (var i = 0; i < args.Length; i++)
        {
            cmd.Parameters.AddWithValue("$p" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), Normalize(args[i]));
        }

        return cmd;
    }

    private static object Normalize(object? value) => value switch
    {
        null => DBNull.Value,
        bool b => b ? 1L : 0L,
        Enum e => Convert.ToInt64(e, System.Globalization.CultureInfo.InvariantCulture),
        int i => (long)i,
        _ => value,
    };

    public static int Exec(SqliteConnection connection, SqliteTransaction? transaction, string sql, params object?[] args)
    {
        using var cmd = Command(connection, transaction, sql, args);
        return cmd.ExecuteNonQuery();
    }

    public static object? Scalar(SqliteConnection connection, SqliteTransaction? transaction, string sql, params object?[] args)
    {
        using var cmd = Command(connection, transaction, sql, args);
        var value = cmd.ExecuteScalar();
        return value is DBNull ? null : value;
    }

    public static long ScalarLong(SqliteConnection connection, SqliteTransaction? transaction, string sql, params object?[] args)
    {
        var value = Scalar(connection, transaction, sql, args);
        return value is null ? 0L : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    public static List<T> Query<T>(SqliteConnection connection, SqliteTransaction? transaction, string sql, Func<SqliteDataReader, T> map, params object?[] args)
    {
        using var cmd = Command(connection, transaction, sql, args);
        using var reader = cmd.ExecuteReader();
        var list = new List<T>();
        while (reader.Read())
        {
            list.Add(map(reader));
        }

        return list;
    }

    public static long LastInsertId(SqliteConnection connection, SqliteTransaction? transaction) =>
        ScalarLong(connection, transaction, "SELECT last_insert_rowid()");

    public static string? Str(this SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    public static long? NLong(this SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);

    public static long Long(this SqliteDataReader r, int i) => r.IsDBNull(i) ? 0L : r.GetInt64(i);

    public static bool Bool(this SqliteDataReader r, int i) => !r.IsDBNull(i) && r.GetInt64(i) != 0;

    public static int Int(this SqliteDataReader r, int i) => r.IsDBNull(i) ? 0 : (int)r.GetInt64(i);
}
