using Npgsql;

namespace Moltaro.Lattice.PostgreSql;

// Reads the whole answer of a statement under the token of its call. Its last message says that the server is done, which
// for a statement alone is its commit. Npgsql would read it when the reader is disposed, without the token, and would keep
// a failure there to itself.
internal static class Answers
{
    public static async Task<T> ReadAnswerAsync<T>(this NpgsqlCommand command, Func<NpgsqlDataReader, Task<T>> read, CancellationToken token)
    {
        // For a read that fails before the end: the disposal of the reader then reads what is left.
        await using var ending = token.Register(command.Cancel);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var answer = await read(reader).ConfigureAwait(false);
        await reader.NextResultAsync(token).ConfigureAwait(false);
        return answer;
    }

    // The first value of the first row; null without a row.
    public static Task<object?> ReadScalarAsync(this NpgsqlCommand command, CancellationToken token) =>
        command.ReadAnswerAsync(async reader => await reader.ReadAsync(token).ConfigureAwait(false) ? reader.GetValue(0) : null, token);
}
