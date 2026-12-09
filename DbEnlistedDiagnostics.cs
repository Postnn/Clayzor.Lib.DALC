using System.Data.Common;
using System.Runtime.CompilerServices;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Clayzor.Lib.DALC;

// Capture the failing statement inside the transaction. Only DbManager, after releasing
// its connection gate, may notify the circuit about the failure.
internal static class DbEnlistedDiagnostics
{
    internal sealed record Statement(string Text, object? Parameters);

    private static readonly ConditionalWeakTable<SqlException, Statement> Failures = new();

    internal static (SqlException Error, Statement Command)? Take(Exception error)
    {
        if (error is SqlException sql && Failures.TryGetValue(sql, out var statement))
        {
            Failures.Remove(sql);
            return (sql, statement);
        }

        if (error is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
                if (Take(inner) is { } captured)
                    return captured;
            return null;
        }

        return error.InnerException is { } cause ? Take(cause) : null;
    }

    internal static async Task<T> WithSqlContextAsync<T>(CommandDefinition command, Func<CommandDefinition, Task<T>> execute)
    {
        try { return await execute(command); }
        catch (SqlException error)
        {
            Failures.GetValue(error, _ => new Statement(command.CommandText, command.Parameters));
            throw;
        }
    }

    internal static Task<IEnumerable<T>> QueryWithSqlContextAsync<T>(this DbConnection connection, CommandDefinition command) =>
        WithSqlContextAsync(command, value => connection.QueryAsync<T>(value));

    internal static Task<T> QuerySingleWithSqlContextAsync<T>(this DbConnection connection, CommandDefinition command) =>
        WithSqlContextAsync(command, value => connection.QuerySingleAsync<T>(value));

    internal static Task<T?> QuerySingleOrDefaultWithSqlContextAsync<T>(this DbConnection connection, CommandDefinition command) =>
        WithSqlContextAsync(command, value => connection.QuerySingleOrDefaultAsync<T>(value));

    internal static Task<T?> ExecuteScalarWithSqlContextAsync<T>(this DbConnection connection, CommandDefinition command) =>
        WithSqlContextAsync(command, value => connection.ExecuteScalarAsync<T>(value));

    internal static Task<int> ExecuteWithSqlContextAsync(this DbConnection connection, CommandDefinition command) =>
        WithSqlContextAsync(command, value => connection.ExecuteAsync(value));

    internal static Task<T> QueryMultipleWithSqlContextAsync<T>(this DbConnection connection, CommandDefinition command,
        Func<SqlMapper.GridReader, Task<T>> read) => WithSqlContextAsync(command, async value =>
        {
            using var results = await connection.QueryMultipleAsync(value);
            return await read(results);
        });

    internal static Task<T> ReadWithSqlContextAsync<T>(this DbConnection connection, CommandDefinition command,
        Func<DbDataReader, Task<T>> read) => WithSqlContextAsync(command, async value =>
        {
            await using var reader = await connection.ExecuteReaderAsync(value);
            return await read(reader);
        });
}
