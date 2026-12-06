using System.Globalization;
using MySqlConnector;

namespace Mkt.Sync.Persistence.Ecommerce;

internal static class Sql
{
    public static async Task RetryAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await action();
                return;
            }
            catch (MySqlException ex) when (IsTransient(ex) && attempt < 5)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300 * (1 << attempt)), cancellationToken);
            }
        }
    }

    /// <summary>
    /// 1213 é deadlock e 1205 é lock wait timeout — com mais concorrência de
    /// escrita o segundo aparece tanto quanto o primeiro, e antes derrubava o dia.
    /// <c>IsTransient</c> cobre as quedas de conexão que o MySqlConnector sabe
    /// classificar.
    /// </summary>
    private static bool IsTransient(MySqlException error)
        => error.Number is 1213 or 1205 || error.IsTransient;

    public static async Task<int> ExecAsync(
        MySqlConnection connection,
        MySqlTransaction? transaction,
        string sql,
        IReadOnlyList<object?> args,
        CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand(sql, connection, transaction) { CommandTimeout = 120 };
        Add(command, args);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static Task<List<T>> QueryAsync<T>(
        MySqlConnection connection,
        string sql,
        IReadOnlyList<object?> args,
        Func<MySqlDataReader, T> map,
        CancellationToken cancellationToken)
        => QueryAsync(connection, null, sql, args, map, cancellationToken);

    public static async Task<List<T>> QueryAsync<T>(
        MySqlConnection connection,
        MySqlTransaction? transaction,
        string sql,
        IReadOnlyList<object?> args,
        Func<MySqlDataReader, T> map,
        CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand(sql, connection, transaction) { CommandTimeout = 120 };
        Add(command, args);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<T>();
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(map(reader));
        return rows;
    }

    public static string InClause(int start, int count)
    {
        return string.Join(", ", Enumerable.Range(start, count).Select(index => "@p" + index.ToString(CultureInfo.InvariantCulture)));
    }

    public static DateTime ForDb(DateTime value)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => value,
        };
        return DateTime.SpecifyKind(utc, DateTimeKind.Unspecified);
    }

    public static string? Cut(string? value, int max)
    {
        if (string.IsNullOrEmpty(value))
            return value;
        return value.Length <= max ? value : value[..max];
    }

    public static decimal? Money(decimal? value)
    {
        return value is null ? null : decimal.Round(value.Value, 4, MidpointRounding.AwayFromZero);
    }

    private static void Add(MySqlCommand command, IReadOnlyList<object?> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var value = args[i] ?? DBNull.Value;
            var parameter = command.Parameters.AddWithValue("@p" + i.ToString(CultureInfo.InvariantCulture), value);
            if (value is decimal)
            {
                parameter.MySqlDbType = MySqlDbType.NewDecimal;
                parameter.Precision = 16;
                parameter.Scale = 4;
                parameter.Value = value;
            }
            else if (value is DateTime)
            {
                parameter.MySqlDbType = MySqlDbType.DateTime;
                parameter.Value = value;
            }
        }
    }
}
