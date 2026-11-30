// src/Ecr.Infrastructure/Jobs/SourceBindingGateCache.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Активна зв'язка джерела (стан Any, біт RecalculateDependents); біт ReadFromDocument — сирий, без ключа.</summary>
public sealed record SourceGateBinding(int Id, int SourceTemplateId, int RegistryDefId, bool ReadFromDocument);

/// <summary>
/// Ворота хука джерела: активні джерела (<see cref="SourceLink"/>, стан Any, біт RecalculateDependents; біт ReadFromDocument —
/// сирий, без ключа), версії шаблонів-джерел (версія → шаблон) і найбільший Id версії на момент читання (новіша версія —
/// ознака, що знімок треба перечитати).
/// </summary>
/// <remarks>
/// ✎ hse400-direct-ref P2 (DESIGN §3): ключ — шаблон-джерело (зв'язка B80 і пряме посилання <c>DOCVALUE</c>), а не зв'язка.
/// </remarks>
/// <param name="Links">Активні джерела.</param>
/// <param name="SourceTemplateOfVersion">Версія шаблону-джерела → шаблон.</param>
/// <param name="MaxVersionId">Найбільший Id версії на момент читання.</param>
public sealed record SourceBindingGate(
    IReadOnlyList<SourceLink> Links, IReadOnlyDictionary<int, int> SourceTemplateOfVersion, int MaxVersionId)
{
    /// <summary>Зв'язки серед активних джерел.</summary>
    public IReadOnlyList<SourceGateBinding> Bindings => [.. Links
        .Where(l => l.BindingId is not null)
        .Select(l => new SourceGateBinding(l.BindingId!.Value, l.SourceTemplateId, l.RegistryDefId!.Value, l.ReadFromDocument))];

    /// <summary>
    /// Ворота з бази: джерела (<see cref="SourceLinks"/>, один запит без графа), без
    /// активних — більше нічого, інакше версії джерел і найбільший Id версії.
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<SourceBindingGate> LoadAsync(EcrDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var links = (await SourceLinks.LoadAsync(db, ct).ConfigureAwait(false))
            .Where(l => l.State == DocumentSourceState.Any && l.RecalculateDependents)
            .ToList();
        if (links.Count == 0)
        {
            return new SourceBindingGate(links, new Dictionary<int, int>(), int.MaxValue);
        }

        var templates = links.Select(b => b.SourceTemplateId).Distinct().ToList();
        var versions = await db.TemplateVersions.AsNoTracking()
            .Where(v => templates.Contains(v.TemplateId))
            .Select(v => new { v.Id, v.TemplateId })
            .ToDictionaryAsync(v => v.Id, v => v.TemplateId, ct)
            .ConfigureAwait(false);
        var maxVersion = await db.TemplateVersions.AsNoTracking().MaxAsync(v => (int?)v.Id, ct).ConfigureAwait(false) ?? 0;

        return new SourceBindingGate(links, versions, maxVersion);
    }
}

/// <summary>
/// B179 L2 (perf, «perf max»): процесний кеш <see cref="SourceBindingGate"/>. Задача формул НЕ-джерела не звертається до
/// бази взагалі: джерела й версії шаблонів-джерел — з кешу, версії документа — з уже прочитаних екземплярів проходу.
/// </summary>
/// <remarks>
/// <para>
/// Інвалідація: явна — <see cref="ISourceBindingGateInvalidation.Invalidate"/> (перемикач стану зв'язки,
/// <c>SwitchDocumentSourceStateHandler</c>); версія новіша за <see cref="SourceBindingGate.MaxVersionId"/> — перечитування
/// (нова версія шаблону-джерела чи споживача з новим <c>DOCVALUE</c>); страховка — <see cref="Lifetime"/>.
/// </para>
/// <para>
/// ⚠ Кілька процесів (Api + Ecr.Worker, кілька вузлів): явне скидання діє лише в процесі перемикача; решта бачать зміну
/// зв'язки не пізніше за <see cref="Lifetime"/>. Зв'язки інакше змінює лише сід на старті (новий процес — порожній кеш).
/// </para>
/// </remarks>
public sealed class SourceBindingGateCache : ISourceBindingGateInvalidation
{
    /// <summary>Страхувальний TTL знімка (межа застарілості між процесами).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    private sealed record Entry(SourceBindingGate Gate, long LoadedAtTicks);

    private volatile Entry? _entry;

    /// <summary>Скільки разів знімок справді читали з бази (для тестів).</summary>
    public int Loads => _loads;

    private int _loads;

    /// <summary>Знімок воріт: з кешу, або з бази, якщо кеш порожній, скинутий чи старший за <see cref="Lifetime"/>.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<SourceBindingGate> GetAsync(EcrDbContext db, CancellationToken ct)
    {
        var entry = _entry;
        if (entry is not null && Environment.TickCount64 - entry.LoadedAtTicks < (long)Lifetime.TotalMilliseconds)
        {
            return entry.Gate;
        }

        return await ReloadAsync(db, ct).ConfigureAwait(false);
    }

    /// <summary>Перечитує знімок примусово (новіша версія шаблону, ніж відома знімку).</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<SourceBindingGate> ReloadAsync(EcrDbContext db, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        var generation = Volatile.Read(ref _generation);
        var gate = await SourceBindingGate.LoadAsync(db, ct).ConfigureAwait(false);
        Interlocked.Increment(ref _loads);

        // ⚠ Скидання під час читання: прочитане могло бути ДО коміту перемикача — не кешуємо (наступний виклик перечитає).
        if (Volatile.Read(ref _generation) == generation)
        {
            _entry = new Entry(gate, started);
        }

        return gate;
    }

    private int _generation;

    /// <inheritdoc />
    public void Invalidate()
    {
        Interlocked.Increment(ref _generation);
        _entry = null;
    }
}
