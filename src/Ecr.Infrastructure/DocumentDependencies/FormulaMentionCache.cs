// src/Ecr.Infrastructure/DocumentDependencies/FormulaMentionCache.cs
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.DocumentDependencies;

/// <summary>Формула версії шаблону, текст якої згадує шукану ASCII-назву (без регістру).</summary>
/// <param name="Id">Формула.</param>
/// <param name="TableDefId">Таблиця.</param>
/// <param name="ColumnDefId">Колонка; <c>null</c> — формула рядка.</param>
/// <param name="Expression">Текст.</param>
/// <param name="Dialect">Діалект.</param>
public sealed record FormulaMention(int Id, int TableDefId, int? ColumnDefId, string Expression, ExpressionDialect Dialect);

/// <summary>
/// b25: формули версій, що згадують назву (<c>DOCVALUE</c>, код довідника складу), — один екземпляр на процес. Доти текстовий
/// пошук по всіх формулах версії повторювався на кожну панель проблем, ворота подання й збірку графа залежностей.
/// </summary>
/// <remarks>
/// ⛔ Кешуються лише версії, що вийшли з чернетки: їхні формули незмінні (тригер <c>cfg.TR_FormulaDef_Immutable</c>: ні додати,
/// ні змінити, ні видалити), тож інвалідації немає. Чернетка читається щоразу. Статус читається ДО текстів. Ключ містить базу.
/// </remarks>
public sealed class FormulaMentionCache
{
    /// <summary>Скільки записів тримати (база × назва × версія); понад — кеш скидається цілком.</summary>
    public const int MaxEntries = 2048;

    private readonly Ecr.Application.Common.BoundedCache<(string Scope, string Needle, int VersionId), IReadOnlyList<FormulaMention>> _entries = new(MaxEntries);

    /// <summary>Скільки записів лежить у кеші (для тестів межі).</summary>
    internal int Count => _entries.Count;

    /// <summary>Кладе запис (для тестів межі); звичайний шлях — <see cref="GetAsync"/>.</summary>
    internal void Put(string scope, string needle, int versionId) => _entries.Set((scope, needle, versionId), []);
    private long _loads;

    /// <summary>Скільки разів тексти довелося читати з бази.</summary>
    public long Loads => Interlocked.Read(ref _loads);

    /// <summary>Формули версій, що згадують назву; кожна запитана версія є в словнику.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="versionIds">Версії шаблонів.</param>
    /// <param name="needle">Назва (ASCII, без регістру).</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<FormulaMention>>> GetAsync(
        EcrDbContext db, IReadOnlyCollection<int> versionIds, string needle, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(versionIds);
        ArgumentException.ThrowIfNullOrEmpty(needle);

        var upper = needle.ToUpperInvariant();
        var connection = db.Database.GetDbConnection();
        var scope = $"{connection.DataSource}|{connection.Database}";
        var result = new Dictionary<int, IReadOnlyList<FormulaMention>>();
        var missing = new List<int>();
        foreach (var versionId in versionIds.Distinct())
        {
            if (_entries.TryGetValue((scope, upper, versionId), out var known))
            {
                result[versionId] = known;
            }
            else
            {
                missing.Add(versionId);
            }
        }

        if (missing.Count == 0)
        {
            return result;
        }

        // ⛔ Усередині транзакції «вийшла з чернетки» може відкотитись (публікація з відмовою) — такі версії читаємо, але не кладемо.
        var committed = db.Database.CurrentTransaction is null && System.Transactions.Transaction.Current is null;
        Interlocked.Increment(ref _loads);
        var frozen = (await db.TemplateVersions.AsNoTracking()
                .Where(v => missing.Contains(v.Id) && v.Status != TemplateVersionStatus.Draft)
                .Select(v => v.Id)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();
        var rows = (await (
                    from s in db.SheetDefs.AsNoTracking()
                    where missing.Contains(s.TemplateVersionId)
                    join t in db.TableDefs.AsNoTracking() on s.Id equals t.SheetDefId
                    join f in db.FormulaDefs.AsNoTracking() on t.Id equals f.TableDefId
                    where !f.IsDeleted
                          && EF.Functions.Collate(EcrDbContext.SqlUpper(f.Expression), MethodologyRegistryEdges.BinaryCollation).Contains(upper)
                    orderby f.Id
                    select new { s.TemplateVersionId, f.Id, f.TableDefId, f.ColumnDefId, f.Expression, f.Dialect })
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(r => r.TemplateVersionId);
        foreach (var versionId in missing)
        {
            IReadOnlyList<FormulaMention> found =
                [.. rows[versionId].Select(r => new FormulaMention(r.Id, r.TableDefId, r.ColumnDefId, r.Expression, r.Dialect))];
            result[versionId] = found;
            if (committed && frozen.Contains(versionId))
            {
                _entries.Set((scope, upper, versionId), found);
            }
        }

        return result;
    }
}
