using Microsoft.Data.SqlClient;

namespace Ecr.TestKit;

/// <summary>
/// Повертає проєкти, переведені тестом у режим власника, назад у <c>Legacy</c> — спільна база колекції <c>SqlServer</c> живе
/// весь прогін, а режим власника — ознака ВСІЄЇ бази (<c>OwnerScopedProjectIds</c> у кожному профілі).
/// </summary>
/// <remarks>
/// ✎ b31 (test-ownermode-cleanup): <c>OwnerModeApiTests</c> (+ часткові), <c>OwnerModeMixedTemplatesApiTests</c>,
/// <c>DocumentYearsApiTests</c> лишали 14-29 проєктів режиму власника; огляд кампанії ховає лічильники аркушів читачу без
/// <c>Document.ViewAll</c>, і контроль <c>HiddenSheetRouteMatrixTests</c> червонів залежно від порядку класів. Клас бере
/// <see cref="CaptureAsync"/> у <c>InitializeAsync</c> (найбільший <c>doc.Project.Id</c> ДО тесту) і викликає
/// <see cref="ResetSinceAsync"/> у <c>DisposeAsync</c>: скидаються лише проєкти, створені цим тестом (<c>Id</c> більший за
/// знімок); класи колекції виконуються послідовно, тож чужих живих даних це не чіпає.
/// </remarks>
public static class OwnerModeTestCleanup
{
    /// <summary>Найбільший ідентифікатор проєкту зараз (0 — проєктів немає).</summary>
    /// <param name="connectionString">Рядок підключення до спільної тестової бази.</param>
    /// <returns>Знімок для <see cref="ResetSinceAsync"/>.</returns>
    public static async Task<int> CaptureAsync(string connectionString)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionString);

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ISNULL(MAX(Id), 0) FROM doc.Project;";
        return Convert.ToInt32(await command.ExecuteScalarAsync().ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Повертає в <c>Legacy</c> (0) усі проєкти режиму власника з <c>Id</c> більшим за знімок.</summary>
    /// <param name="connectionString">Рядок підключення до спільної тестової бази.</param>
    /// <param name="maxProjectIdBefore">Знімок <see cref="CaptureAsync"/>.</param>
    /// <returns>Кількість скинутих проєктів.</returns>
    public static async Task<int> ResetSinceAsync(string connectionString, int maxProjectIdBefore)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionString);

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE doc.Project SET DocumentAccessMode = 0 WHERE Id > @before AND DocumentAccessMode <> 0;";
        command.Parameters.AddWithValue("@before", maxProjectIdBefore);
        return await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }
}
