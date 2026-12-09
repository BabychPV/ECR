// tests/Ecr.Adapters.Tests/PiAf/ConnectionSlotTests.cs
using Ecr.Adapters.PiAf;
using Xunit;

namespace Ecr.Adapters.Tests.PiAf;

/// <summary>
/// Оренда з'єднання адаптера PI SQL Client (D-462/D-464) після дефекту 2026-12-09 source-test-hang, AC-1: «осиротіле»
/// з'єднання (читання завершилось уже ПІСЛЯ того, як викликач його покинув за дедлайном) в оренду не повертається, а
/// перевірка з'єднання (<c>fresh</c>) завжди відкриває нове.
/// </summary>
/// <remarks>
/// ⛔ Живого ODBC тут немає — правила оренди винесено в <see cref="ConnectionSlot{TConnection}"/> і перевіряються на
/// підставному з'єднанні. Мутації (кожна збирається): <c>reusable = true</c> замість <c>!ct.IsCancellationRequested</c> —
/// червоніє «осиротіле»; прибрати <c>!fresh</c> в <c>LeaseAsync</c> — червоніє «перевірка відкриває нове».
/// </remarks>
public sealed class ConnectionSlotTests
{
    private const string Key = "2\u001fServer=pi\u001f\u001fAAA=";

    [Fact]
    [Trait("Defect", "source-test-hang")]
    public async Task Успішне_читання_повертає_зєднання_і_наступне_його_бере()
    {
        await using var slot = Slot();
        var opened = new List<FakeConnection>();

        await slot.UseAsync(Key, fresh: false, Open(opened), _ => Task.FromResult(1), CancellationToken.None);
        await slot.UseAsync(Key, fresh: false, Open(opened), _ => Task.FromResult(2), CancellationToken.None);

        Assert.Single(opened);
        Assert.True(slot.HasIdle);
        Assert.False(opened[0].Disposed);
    }

    [Fact]
    [Trait("Defect", "source-test-hang")]
    public async Task Осиротіле_зєднання_не_повертається_в_оренду_а_закривається()
    {
        await using var slot = Slot();
        var opened = new List<FakeConnection>();
        using var abandoned = new CancellationTokenSource();
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var reading = slot.UseAsync(Key, fresh: false, Open(opened), _ => release.Task, abandoned.Token);

        // Викликач покинув читання (дедлайн перевірки / ліміт прогону), драйвер дочитав пізніше.
        await abandoned.CancelAsync();
        release.SetResult(7);
        Assert.Equal(7, await reading.WaitAsync(TimeSpan.FromSeconds(10)));

        // ⛔ Було (PiSqlClientDataSource.WithConnectionAsync: `reusable = true` після будь-якого успішного читання):
        // з'єднання, що висіло на напіввідкритому сокеті, лягало у вільні й діставалося наступному читанню.
        Assert.False(slot.HasIdle);
        Assert.True(Assert.Single(opened).Disposed);
    }

    [Fact]
    [Trait("Defect", "source-test-hang")]
    public async Task Перевірка_зєднання_відкриває_нове_і_закриває_вільне()
    {
        await using var slot = Slot();
        var opened = new List<FakeConnection>();

        await slot.UseAsync(Key, fresh: false, Open(opened), _ => Task.FromResult(1), CancellationToken.None);
        await slot.UseAsync(Key, fresh: true, Open(opened), _ => Task.FromResult(1), CancellationToken.None);

        Assert.Equal(2, opened.Count);
        Assert.True(opened[0].Disposed);
        Assert.False(opened[1].Disposed);
    }

    [Fact]
    [Trait("Defect", "source-test-hang")]
    public async Task Невдале_читання_і_інший_ключ_дають_нове_зєднання()
    {
        await using var slot = Slot();
        var opened = new List<FakeConnection>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => slot.UseAsync<int>(
            Key, fresh: false, Open(opened), _ => throw new InvalidOperationException("обрив"), CancellationToken.None));
        Assert.True(opened[0].Disposed);

        await slot.UseAsync(Key, fresh: false, Open(opened), _ => Task.FromResult(1), CancellationToken.None);
        await slot.UseAsync("інше джерело", fresh: false, Open(opened), _ => Task.FromResult(1), CancellationToken.None);

        Assert.Equal(3, opened.Count);
        Assert.True(opened[1].Disposed);
    }

    private static ConnectionSlot<FakeConnection> Slot() => new(static c => !c.Disposed);

    private static Func<Task<FakeConnection>> Open(List<FakeConnection> opened)
        => () =>
        {
            var connection = new FakeConnection();
            opened.Add(connection);
            return Task.FromResult(connection);
        };

    /// <summary>Підставне з'єднання: «відкрите», доки не закрите.</summary>
    internal sealed class FakeConnection : IAsyncDisposable, IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
