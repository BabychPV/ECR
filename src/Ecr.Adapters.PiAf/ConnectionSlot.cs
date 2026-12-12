// src/Ecr.Adapters.PiAf/ConnectionSlot.cs
namespace Ecr.Adapters.PiAf;

/// <summary>
/// Одне вільне з'єднання адаптера на повторне використання (D-462/D-464) — оренда й повернення окремо від ODBC, щоб
/// правила повернення перевірялися без драйвера.
/// </summary>
/// <remarks>
/// ⛔ source-test-hang (2026-12-09): з'єднання повертається в оренду лише після УСПІШНОГО читання, чий токен НЕ
/// скасовано. Скасований токен означає, що викликач читання покинув (дедлайн перевірки, ліміт прогону через
/// <c>WaitAsync</c>): драйвер міг висіти на напіввідкритому сокеті хвилинами, і таке «осиротіле» з'єднання наступне
/// читання отримало б мертвим. Перевірка з'єднання (<see cref="UseAsync{T}"/> з <c>fresh</c>) завжди відкриває нове:
/// вона має перевіряти мережу зараз, а не старий сокет.
/// </remarks>
/// <typeparam name="TConnection">З'єднання (у виробництві — <c>OdbcConnection</c>).</typeparam>
/// <param name="isOpen">Чи з'єднання ще відкрите.</param>
internal sealed class ConnectionSlot<TConnection>(Func<TConnection, bool> isOpen) : IAsyncDisposable, IDisposable
    where TConnection : class, IAsyncDisposable, IDisposable
{
    private Idle? idle;

    /// <summary>Чи є вільне з'єднання (для тестів).</summary>
    internal bool HasIdle => Volatile.Read(ref idle) is not null;

    /// <summary>Читання орендованим з'єднанням; після нього з'єднання повертається або закривається.</summary>
    /// <param name="key">Що відкрито: джерело, адреси, версія рядка. Інший ключ — нове з'єднання.</param>
    /// <param name="fresh"><c>true</c> — не брати вільне, відкрити нове (перевірка з'єднання).</param>
    /// <param name="open">Відкриває нове з'єднання.</param>
    /// <param name="read">Саме читання.</param>
    /// <param name="ct">Токен читання; скасований після читання — з'єднання не повертається.</param>
    public async Task<T> UseAsync<T>(
        string key, bool fresh, Func<Task<TConnection>> open, Func<TConnection, Task<T>> read, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(read);

        var connection = await LeaseAsync(key, fresh, open).ConfigureAwait(false);
        var reusable = false;

        try
        {
            var result = await read(connection).ConfigureAwait(false);

            // ⛔ Читання завершилось, але викликач його вже покинув — з'єднання «осиротіле», в оренду не повертається.
            reusable = !ct.IsCancellationRequested;
            return result;
        }
        finally
        {
            await ReturnAsync(connection, key, reusable).ConfigureAwait(false);
        }
    }

    /// <summary>Бере вільне з'єднання з тим самим ключем або відкриває нове.</summary>
    private async Task<TConnection> LeaseAsync(string key, bool fresh, Func<Task<TConnection>> open)
    {
        if (Interlocked.Exchange(ref idle, null) is { } free)
        {
            if (!fresh && string.Equals(free.Key, key, StringComparison.Ordinal) && isOpen(free.Connection))
            {
                return free.Connection;
            }

            await free.Connection.DisposeAsync().ConfigureAwait(false);
        }

        return await open().ConfigureAwait(false);
    }

    /// <summary>Повертає з'єднання на повторне використання або закриває його.</summary>
    private async Task ReturnAsync(TConnection connection, string key, bool reusable)
    {
        if (reusable
            && isOpen(connection)
            && Interlocked.CompareExchange(ref idle, new Idle(connection, key), null) is null)
        {
            return;
        }

        await connection.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref idle, null) is { } free)
        {
            await free.Connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Dispose() => Interlocked.Exchange(ref idle, null)?.Connection.Dispose();

    /// <summary>Вільне з'єднання і ключ, з яким його відкрито.</summary>
    private sealed record Idle(TConnection Connection, string Key);
}
