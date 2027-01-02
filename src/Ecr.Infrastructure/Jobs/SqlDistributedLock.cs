using Microsoft.Data.SqlClient;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Взаємовиключення між ІНСТАНСАМИ застосунку через <c>sp_getapplock</c>.
/// </summary>
/// <remarks>
/// ⛔ Q-223 (`Jobs`-секція): D-32 вимагає ≥2 інстанси застосунку за
/// балансувальником, а нічні/погодинні задачі ставилися в Quartz на
/// КОЖНОМУ інстансі окремо (`RecurringScheduleService`) — кожен інстанс
/// тримає свій ВЛАСНИЙ `in-memory` планувальник, і той самий крон-триґер
/// спрацьовує в кожному одночасно. Без координації N інстансів виконують
/// той самий job N разів на кожен тик.
///
/// Той самий примітив, що вже в `StartupSequence.ApplySchemaModeAsync`
/// (там — навколо міграції), але з ІНШОЮ семантикою: міграція має
/// зачекати й виконатися рівно один раз; повторний прогін нічної задачі
/// не повинен чекати й виконуватися ПІЗНІШЕ — він має просто ПРОПУСТИТИ
/// цей тик, якщо інший інстанс уже виконує той самий job
/// (`@LockTimeout = 0`, не блокуюча спроба).
///
/// Лок тримається на ОКРЕМОМУ, виділеному з'єднанні на весь час виконання
/// job'и: `sp_getapplock @LockOwner = 'Session'` прив'язаний до сесії, що
/// його взяла, і звільняється лише тим самим з'єднанням (або
/// автоматично, коли з'єднання рветься) — реюзати з'єднання, яким job
/// сама читає/пише дані, означало б, що ЇЇ власні `SqlConnection`
/// (через EF `DbContext`) можуть закритися чи змінитися всередині
/// виконання, а лок має пережити все це незмінним.
/// </remarks>
public sealed class SqlDistributedLock : IAsyncDisposable
{
    private readonly SqlConnection connection;
    private readonly string resource;
    private bool released;
    private SqlLockSideBatch? beforeRelease;

    private SqlDistributedLock(SqlConnection connection, string resource)
    {
        this.connection = connection;
        this.resource = resource;
    }

    /// <summary>
    /// Пробує взяти лок негайно, без очікування. <c>null</c> — інший
    /// інстанс/сесія вже тримає той самий ресурс просто зараз.
    /// </summary>
    public static Task<SqlDistributedLock?> TryAcquireAsync(
        string connectionString, string resource, CancellationToken ct)
        => AcquireAsync(connectionString, resource, TimeSpan.Zero, ct);

    /// <summary>
    /// Бере лок, чекаючи не довше за <paramref name="timeout"/>. <c>null</c> — не
    /// дочекалися: ресурс досі тримає інша сесія.
    /// </summary>
    /// <remarks>
    /// ⚠ Скасування <paramref name="ct"/> під час очікування — <see cref="OperationCanceledException"/>,
    /// а не <see cref="SqlException"/> «operation cancelled»: витіснена задача
    /// (<c>EnqueueExclusiveAsync</c>) мусить виглядати скасованою, а не зламаною.
    /// </remarks>
    public static Task<SqlDistributedLock?> AcquireAsync(
        string connectionString, string resource, TimeSpan timeout, CancellationToken ct)
        => AcquireAsync(connectionString, resource, timeout, side: null, ct);

    /// <summary>
    /// Як <see cref="AcquireAsync(string, string, TimeSpan, CancellationToken)"/>, і в ТОМУ Ж зверненні до СУБД — ще
    /// <paramref name="side"/> (виконується за будь-якого результату спроби; <c>@result</c> — код <c>sp_getapplock</c>).
    /// </summary>
    /// <remarks>
    /// ✎ integ-recalc-coalesce (стеля звернень задачі формул, <c>FormulaJobFixedCostTests</c>): позначка прогону документа
    /// їде разом зі взяттям лока, а не окремим з'єднанням і командою.
    /// </remarks>
    public static async Task<SqlDistributedLock?> AcquireAsync(
        string connectionString, string resource, TimeSpan timeout, SqlLockSideBatch? side, CancellationToken ct)
    {
        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);

            await using var acquire = connection.CreateCommand();
            acquire.CommandText =
                "DECLARE @result int; " +
                "EXEC @result = sp_getapplock @Resource = @Resource, @LockMode = 'Exclusive', " +
                "@LockOwner = 'Session', @LockTimeout = @Timeout; " +
                "SELECT @result;" +
                (side is null ? string.Empty : "\n" + side.Sql);
            acquire.Parameters.AddWithValue("@Resource", resource);
            acquire.Parameters.AddWithValue("@Timeout", (int)timeout.TotalMilliseconds);
            if (side is not null)
            {
                foreach (var parameter in side.Parameters())
                {
                    acquire.Parameters.Add(parameter);
                }
            }

            // Команда не має впасти за власним таймаутом раніше, ніж лок за своїм.
            acquire.CommandTimeout = (int)Math.Ceiling(timeout.TotalSeconds) + 30;

            int result;
            try
            {
                await using var reader = await acquire.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("sp_getapplock returned no result.");
                }

                result = reader.GetInt32(0);
                if (side?.Read is { } read && await reader.NextResultAsync(ct).ConfigureAwait(false))
                {
                    await read(reader, ct).ConfigureAwait(false);
                }
            }
            catch (SqlException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }

            // sp_getapplock: 0/1 — узято (1 — були інші охочі); від'ємне —
            // не взято (-1 — «зайнято» / не дочекалися в межах @LockTimeout).
            if (result < 0)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            return new SqlDistributedLock(connection, resource);
        }
        catch
        {
            await LetGoAsync(connection, resource).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Closes a connection whose session may hold the lock. A closed connection goes back to the pool with its session, and the session keeps
    /// the lock until somebody takes that connection again: F440, a document nobody could calculate for minutes. So the lock is given back
    /// by name, and if the server does not take it, the pool does not keep the connection.
    /// </summary>
    private static async Task LetGoAsync(SqlConnection connection, string resource)
    {
        try
        {
            if (connection.State == System.Data.ConnectionState.Open)
            {
                await using var release = connection.CreateCommand();
                release.CommandText =
                    "IF @@TRANCOUNT > 0 ROLLBACK; " +
                    "IF APPLOCK_MODE('public', @Resource, 'Session') <> 'NoLock' " +
                    "EXEC sp_releaseapplock @Resource = @Resource, @LockOwner = 'Session';";
                release.CommandTimeout = AskSeconds;
                release.Parameters.AddWithValue("@Resource", resource);
                await release.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            SqlConnection.ClearPool(connection);
        }
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Команди, що підуть у ТОМУ Ж зверненні, що й звільнення лока, перед <c>sp_releaseapplock</c> (сесія ще тримає лок).
    /// </summary>
    /// <param name="batch">Команди; <c>null</c> — лише звільнення.</param>
    /// <remarks>An error of these commands does not keep the lock: it is given back by a command of its own.</remarks>
    public void BeforeRelease(SqlLockSideBatch? batch) => beforeRelease = batch;

    /// <summary>
    /// How long the server may take to say whether the lock is held. The one who asks holds the locks of the sheets, and submissions
    /// wait for those: the default 30 s is too long.
    /// </summary>
    private const int AskSeconds = 5;

    /// <summary>The server did not answer <see cref="IsHeldAsync"/>.</summary>
    private bool unanswered;

    /// <summary>Whether this session still holds the lock. One command on the lock's own connection.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> - the session ended and the server gave the lock away; it is not coming back.</returns>
    /// <remarks>
    /// The lock itself is asked for, not the connection: SqlClient reopens a broken idle connection by itself, so any other
    /// command would succeed in a new session that holds nothing.
    /// </remarks>
    public async Task<bool> IsHeldAsync(CancellationToken ct)
    {
        try
        {
            await using var ask = connection.CreateCommand();
            ask.CommandText = "SELECT APPLOCK_MODE('public', @Resource, 'Session');";
            ask.CommandTimeout = AskSeconds;
            ask.Parameters.AddWithValue("@Resource", resource);
            return await ask.ExecuteScalarAsync(ct).ConfigureAwait(false) is "Exclusive";
        }
        catch (SqlException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            // Not answered, not opened again: without an answer the lock does not count as held.
            unanswered = true;
            return false;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (released)
        {
            return;
        }

        released = true;
        var freed = false;

        try
        {
            await using var release = connection.CreateCommand();
            release.CommandText = (beforeRelease is null ? string.Empty : beforeRelease.Sql + "\n")
                + "EXEC sp_releaseapplock @Resource = @Resource, @LockOwner = 'Session';";
            release.Parameters.AddWithValue("@Resource", resource);
            if (beforeRelease is not null)
            {
                foreach (var parameter in beforeRelease.Parameters())
                {
                    release.Parameters.Add(parameter);
                }
            }
            await release.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            freed = true;
        }
        catch (SqlException)
        {
            // З'єднання вже розірване (напр., SQL Server перезапущено) —
            // сесія й так забирає лок із собою, коли рветься.
        }
        catch (InvalidOperationException) when (unanswered || connection.State != System.Data.ConnectionState.Open)
        {
            // The same, noticed by an earlier command: the client has already closed the connection, or is about to (for a moment it
            // refuses commands and still calls itself open). Thrown from here, it would take the place of the reason the job stopped for.
        }
        finally
        {
            await (freed ? connection.DisposeAsync().AsTask() : LetGoAsync(connection, resource)).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Команди, що їдуть у тому ж зверненні до СУБД, що взяття чи звільнення <see cref="SqlDistributedLock"/>.
/// </summary>
/// <param name="Sql">Текст (параметри — з <paramref name="Parameters"/>; імена <c>@Resource</c>, <c>@Timeout</c>, <c>@result</c> зайняті).</param>
/// <param name="Parameters">Нові екземпляри параметрів на кожне звернення.</param>
/// <param name="Read">Читач наступного набору рядків після коду лока; <c>null</c> — не читати.</param>
public sealed record SqlLockSideBatch(
    string Sql,
    Func<IEnumerable<SqlParameter>> Parameters,
    Func<SqlDataReader, CancellationToken, Task>? Read = null);
