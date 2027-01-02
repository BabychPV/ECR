// src/Ecr.Infrastructure/Jobs/MaterializationTargets.cs
using System.Data;
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Адресат задачі матеріалізації: пара «сутність джерела + екземпляр таблиці»
/// разом із межами періоду екземпляра.
/// </summary>
/// <param name="SourceEntityId">Сутність джерела.</param>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="PeriodKey">Період екземпляра.</param>
/// <param name="PeriodStart">Перший день періоду.</param>
/// <param name="PeriodEnd">Останній день періоду, включно.</param>
/// <param name="TimeZoneId">Пояс проєкту.</param>
/// <param name="State">Стан періоду в мить добору.</param>
/// <param name="TableDefId">Таблиця екземпляра.</param>
/// <param name="HasBindings">
/// ✎ D-603: ця задача згортає прив'язки комірок таблиці для ВСІХ документів проєкту за період
/// (<see cref="MaterializeTask.CellBindings"/>) — рівно одна на (сутність, проєкт, період, таблиця).
/// </param>
internal sealed record MaterializationTarget(
    int SourceEntityId,
    int ProjectId,
    long DocumentId,
    long TableInstanceId,
    int PeriodKey,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string? TimeZoneId,
    Domain.Enums.PeriodState State,
    int TableDefId = 0,
    bool HasBindings = false)
{
    /// <summary>Межі періоду в UTC у поясі проєкту (<c>D-68</c>, <c>D16-03</c>).</summary>
    public Domain.Entities.Documents.Period.UtcRange UtcBounds()
        => Domain.Entities.Documents.Period.UtcBounds(
            PeriodStart, PeriodEnd, Domain.ValueObjects.SiteTimeZone.Create(TimeZoneId).ToTimeZoneInfo());
}

/// <summary>
/// Добір адресатів матеріалізації — ОДИН запит на обидва шляхи постановки:
/// збір (<see cref="CollectionJob"/>) і перехід періоду
/// (<see cref="MaterializationScheduler"/>).
/// </summary>
/// <remarks>
/// ⛔ Спільний, а не дві копії. Правило «хто отримує задачу» — матеріалізовані
/// мапінги (<c>TargetRowKey</c> і <c>TargetColumnDefId</c> задані, мапінг
/// активний) і лише в таблицю, якій належить колонка мапінгу (суміжне
/// <c>D16-03</c>, 23ad0b34), — розійшлося б між копіями першою ж правкою, і
/// один шлях ставив би задачі, яких інший не ставить.
/// </remarks>
internal static class MaterializationTargets
{
    /// <summary>
    /// Заводить екземпляри таблиць документів, у які мапінг сутності пише, але яких ще немає.
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="rowStore">Сховище рядків; <c>null</c> - нічого не робимо.</param>
    /// <param name="sourceEntityId">Лише ця сутність джерела.</param>
    /// <param name="projectId">Лише цей проєкт.</param>
    /// <param name="periodKeys">Лише ці періоди (разом із <paramref name="projectId"/>).</param>
    /// <param name="periodEndNotBefore">Грубий фільтр: період кінчається не раніше цієї дати.</param>
    /// <param name="periodStartNotAfter">Грубий фільтр: період починається не пізніше цієї дати.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="openedForDocumentId">Only this document, in closed months that were opened for it.</param>
    /// <remarks>
    /// ⛔ RC14B P3-2: екземпляри (<c>doc.TableInstance</c>) створюються ліниво - першим читанням таблиць
    /// документа, а <see cref="FindAsync"/> добирає адресатів лише за ІСНУЮЧИМИ екземплярами. Перший збір
    /// одразу після створення документа не мав кого писати; значення з'являлися лише після другого збору.
    /// Тут екземпляри заводяться тим самим <c>EnsureTableInstancesAsync</c>, що й при відкритті документа,
    /// - лише для відкритих періодів (<c>Open</c>/<c>Grace</c>: у <c>Scheduled</c> і <c>Closed</c>
    /// матеріалізація нічого не пише) і лише для аркушів, які документ містить.
    /// </remarks>
    public static async Task EnsureInstancesAsync(
        EcrDbContext db,
        IRowStore? rowStore,
        int? sourceEntityId,
        int? projectId,
        IReadOnlyCollection<int>? periodKeys,
        DateOnly? periodEndNotBefore,
        DateOnly? periodStartNotAfter,
        CancellationToken ct,
        long? openedForDocumentId = null)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (rowStore is null)
        {
            return;
        }

        // F425: the months asked for are closed, but have been opened for this document.
        var months = db.Periods.AsNoTracking();
        var documents = db.Documents.AsNoTracking();
        if (openedForDocumentId is { } only)
        {
            documents = documents.Where(d => d.Id == only);
        }
        else
        {
            months = months.Where(p => p.State == Domain.Enums.PeriodState.Open || p.State == Domain.Enums.PeriodState.Grace);
        }

        // ✎ D-603: таблиці, у які пише сутність, — мапінгами (колонка мапінгу) АБО прив'язками комірок (таблиця прив'язки,
        // якір — будь-який активний мапінг тега, зокрема «сирий»). Без другої гілки екземпляри свіжого документа під
        // самими прив'язками не заводились би, і значення PI з'являлись би лише після першого відкриття (RC14B P3-2).
        var writes =
            (from m in db.EntityFieldMaps.AsNoTracking()
             from c in db.ColumnDefs.AsNoTracking()
             where m.IsActive
                   && m.TargetRowKey != null
                   && m.TargetColumnDefId != null
                   && c.Id == m.TargetColumnDefId
             select new { m.SourceEntityId, c.TableDefId })
            .Concat(
                from b in db.CellSourceBindings.AsNoTracking()
                join m in db.EntityFieldMaps.AsNoTracking() on b.EntityFieldMapId equals m.Id
                where b.IsActive && m.IsActive
                select new { m.SourceEntityId, b.TableDefId });

        var query =
            from m in writes
            join td in db.TableDefs.AsNoTracking() on m.TableDefId equals td.Id
            join sd in db.SheetDefs.AsNoTracking() on td.SheetDefId equals sd.Id
            join s in db.DocumentSheets.AsNoTracking() on td.SheetDefId equals s.SheetDefId
            join d in documents on s.DocumentId equals d.Id
            join p in months on d.ProjectId equals p.ProjectId
            where !td.IsDeleted
                  && s.IsIncluded
                  && s.CopyOfId == null // RS (Q5): збір пише лише в оригінал аркуша
                  && !db.TableInstances.Any(t => t.SheetCopyId == null
                                                 && t.DocumentId == d.Id
                                                 && t.TableDefId == td.Id
                                                 && t.PeriodKeyValue == p.PeriodKeyValue)
            select new
            {
                m.SourceEntityId,
                DocumentId = d.Id,
                d.ProjectId,
                p.PeriodKeyValue,
                p.PeriodStart,
                p.PeriodEnd,
                TableDefId = td.Id,

                // ⛔ B2 (знахідка 16): період «до X» — версія мапінгу в шкалі проєкту починається пізніше. Екземпляр такого
                // періоду живе на СТАРІЙ версії: таблиці мапінгу (нової версії) в ньому не буде ніколи, тож «відсутній
                // екземпляр» тут — не той самий доказ, що на звичайному шляху (нижче — окремо, без повторів і відмови).
                BeforeMappingVersion = db.ProjectTemplateVersions.Any(v => v.ProjectId == d.ProjectId
                                                                           && v.TemplateVersionId == sd.TemplateVersionId
                                                                           && v.FromPeriodKey > p.PeriodKeyValue),
            };

        if (sourceEntityId is { } entity)
        {
            query = query.Where(x => x.SourceEntityId == entity);
        }

        if (projectId is { } projectFilter)
        {
            query = query.Where(x => x.ProjectId == projectFilter);
        }

        if (periodKeys is not null)
        {
            var keys = periodKeys.ToList();
            query = query.Where(x => keys.Contains(x.PeriodKeyValue));
        }

        if (periodEndNotBefore is { } endFrom)
        {
            query = query.Where(x => x.PeriodEnd >= endFrom);
        }

        if (periodStartNotAfter is { } startTo)
        {
            query = query.Where(x => x.PeriodStart <= startTo);
        }

        // ⛔ B2 (знахідка 16): період «до X» уже має екземпляр ТІЄЇ САМОЇ таблиці старої версії — нічого не бракує.
        var correspondences = MappingTargetResolver.Correspondences(db);
        query = query.Where(x => !x.BeforeMappingVersion
                                 || !db.TableInstances.Any(t => t.SheetCopyId == null
                                                                && t.DocumentId == x.DocumentId
                                                                && t.PeriodKeyValue == x.PeriodKeyValue
                                                                && correspondences.Any(k => k.MapTableDefId == x.TableDefId
                                                                                            && k.TableDefId == t.TableDefId)));

        // ⚠ B2: пару періоду «до X» без екземпляра заводимо ОДИН раз і не перевіряємо: стара версія може не мати цієї
        // таблиці зовсім (додана новою версією) — тоді заводити нічого, і це не збій. Звичайні пари — першими.
        var ensuredBeforeX = new HashSet<(long DocumentId, int PeriodKey)>();

        // ⛔ Вердикт Land (RC15, P2): два паралельні перші збори в один свіжий документ. Програвший гонку
        // `UQ_TableInstance` у `RowStore.EnsureTableInstancesAsync` ковтає конфлікт і повертає 0 - це
        // правильно (переможець створив усе), але задача мусить у цьому ПЕРЕКОНАТИСЬ, а не припускати:
        // перечитуємо відсутні пари після заведення (до 3 кіл), і якщо екземпляра досі немає - кидаємо
        // виняток (задача Failed/Retry), а не завершуємося «Succeeded» з порожнім результатом.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var found = await query
                .Select(x => new { x.DocumentId, x.PeriodKeyValue, x.BeforeMappingVersion })
                .Distinct()
                .OrderBy(x => x.BeforeMappingVersion)
                .ThenBy(x => x.PeriodKeyValue)
                .ThenBy(x => x.DocumentId)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var beforeX = found
                .Where(x => x.BeforeMappingVersion && ensuredBeforeX.Add((x.DocumentId, x.PeriodKeyValue)))
                .Select(x => new { x.DocumentId, x.PeriodKeyValue })
                .Distinct()
                .ToList();
            var missing = found
                .Where(x => !x.BeforeMappingVersion)
                .Select(x => new { x.DocumentId, x.PeriodKeyValue })
                .Distinct()
                .ToList();

            foreach (var pair in beforeX)
            {
                await rowStore
                    .EnsureTableInstancesAsync(pair.DocumentId, Domain.ValueObjects.PeriodKey.Parse(pair.PeriodKeyValue), ct)
                    .ConfigureAwait(false);
            }

            if (missing.Count == 0)
            {
                return;
            }

            if (attempt == 2)
            {
                throw new InvalidOperationException(
                    "Table instances not created (" + missing.Count.ToString(CultureInfo.InvariantCulture) + "): "
                    + string.Join(
                        ", ",
                        missing.Take(5).Select(m =>
                            $"документ {m.DocumentId.ToString(CultureInfo.InvariantCulture)}, "
                            + $"період {m.PeriodKeyValue.ToString(CultureInfo.InvariantCulture)}"))
                    + ". Матеріалізація не може бути успішною без них.");
            }

            foreach (var pair in missing)
            {
                await rowStore
                    .EnsureTableInstancesAsync(pair.DocumentId, Domain.ValueObjects.PeriodKey.Parse(pair.PeriodKeyValue), ct)
                    .ConfigureAwait(false);
            }
        }
    }

    /// <summary>Адресати, звужені заданими фільтрами; незадані фільтри не звужують.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="sourceEntityId">Лише ця сутність джерела.</param>
    /// <param name="projectId">Лише цей проєкт.</param>
    /// <param name="periodKeys">Лише ці періоди (разом із <paramref name="projectId"/>).</param>
    /// <param name="periodEndNotBefore">Грубий фільтр: період кінчається не раніше цієї дати.</param>
    /// <param name="periodStartNotAfter">Грубий фільтр: період починається не пізніше цієї дати.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="documentId">Only this document; its cell bindings too.</param>
    /// <param name="fieldMapId">Only what this mapping writes itself, without cell bindings.</param>
    public static async Task<List<MaterializationTarget>> FindAsync(
        EcrDbContext db,
        int? sourceEntityId,
        int? projectId,
        IReadOnlyCollection<int>? periodKeys,
        DateOnly? periodEndNotBefore,
        DateOnly? periodStartNotAfter,
        CancellationToken ct,
        long? documentId = null,
        int? fieldMapId = null)
    {
        ArgumentNullException.ThrowIfNull(db);

        var maps = db.EntityFieldMaps.AsNoTracking();
        if (fieldMapId is { } onlyMap)
        {
            maps = maps.Where(m => m.Id == onlyMap);
        }

        // ⚠ Мапінги без `TargetRowKey` не матеріалізуються — і це легальний
        // стан (`D-118`): тег може збиратися для звірки, а не для форми.
        //
        // ⚠ Звуження до таблиці — через колонку мапінгу: пара «сутність +
        // екземпляр» існує, лише коли сутність має мапінг саме в таблицю
        // екземпляра.
        var direct =
            from m in maps
            from c in db.ColumnDefs.AsNoTracking()
            where m.IsActive
                  && m.TargetRowKey != null
                  && m.TargetColumnDefId != null
                  && c.Id == m.TargetColumnDefId
            // RS (Q5): адресати збору — лише екземпляри оригінальних аркушів; копії заповнює людина.
            join t in db.TableInstances.AsNoTracking().OriginalOnly() on c.TableDefId equals t.TableDefId
            join d in db.Documents.AsNoTracking() on t.DocumentId equals d.Id
            join p in db.Periods.AsNoTracking()
                on new { d.ProjectId, t.PeriodKeyValue } equals new { p.ProjectId, p.PeriodKeyValue }
            join project in db.Projects.AsNoTracking() on d.ProjectId equals project.Id
            select new
            {
                m.SourceEntityId,
                d.ProjectId,
                t.DocumentId,
                TableInstanceId = t.Id,
                t.TableDefId,
                t.PeriodKeyValue,
                p.PeriodStart,
                p.PeriodEnd,
                project.TimeZoneId,
                p.State,
            };

        // ⛔ B2 (знахідка 16): після переносу «з місяця X» мапінг вказує на колонку НОВОЇ версії, а екземпляр періоду < X —
        // на таблиці старої: та сама таблиця іншої версії (MappingTargetResolver.Correspondences), і лише для документа,
        // у шкалі проєкту якого версія мапінгу починається ПІЗНІШЕ за період екземпляра. Тією самою командою (UNION ALL);
        // проєкт без переносу цією гілкою нічого не отримує. Колонку версії екземпляра знаходить задача матеріалізації.
        var foreign =
            from m in maps
            from c in db.ColumnDefs.AsNoTracking()
            where m.IsActive
                  && m.TargetRowKey != null
                  && m.TargetColumnDefId != null
                  && c.Id == m.TargetColumnDefId
            join k in MappingTargetResolver.Correspondences(db) on c.TableDefId equals k.MapTableDefId
            join t in db.TableInstances.AsNoTracking().OriginalOnly() on k.TableDefId equals t.TableDefId
            join d in db.Documents.AsNoTracking() on t.DocumentId equals d.Id
            where db.ProjectTemplateVersions.Any(v => v.ProjectId == d.ProjectId
                                                      && v.TemplateVersionId == k.MapVersionId
                                                      && v.FromPeriodKey > t.PeriodKeyValue)
            join p in db.Periods.AsNoTracking()
                on new { d.ProjectId, t.PeriodKeyValue } equals new { p.ProjectId, p.PeriodKeyValue }
            join project in db.Projects.AsNoTracking() on d.ProjectId equals project.Id
            select new
            {
                m.SourceEntityId,
                d.ProjectId,
                t.DocumentId,
                TableInstanceId = t.Id,
                t.TableDefId,
                t.PeriodKeyValue,
                p.PeriodStart,
                p.PeriodEnd,
                project.TimeZoneId,
                p.State,
            };

        var query = direct.Concat(foreign);

        if (documentId is { } document)
        {
            query = query.Where(x => x.DocumentId == document);
        }

        if (sourceEntityId is { } entity)
        {
            query = query.Where(x => x.SourceEntityId == entity);
        }

        if (projectId is { } projectFilter)
        {
            query = query.Where(x => x.ProjectId == projectFilter);
        }

        if (periodKeys is not null)
        {
            var keys = periodKeys.ToList();
            query = query.Where(x => keys.Contains(x.PeriodKeyValue));
        }

        if (periodEndNotBefore is { } endFrom)
        {
            query = query.Where(x => x.PeriodEnd >= endFrom);
        }

        if (periodStartNotAfter is { } startTo)
        {
            query = query.Where(x => x.PeriodStart <= startTo);
        }

        // ⚠ Distinct: кілька мапінгів однієї сутності в одну таблицю — одна
        // задача на екземпляр, а не по задачі на мапінг.
        //
        // The newest first: their jobs are enqueued, and so run, before the older ones.
        var rows = await query
            .Distinct()
            .OrderByDescending(x => x.PeriodKeyValue)
            .ThenBy(x => x.TableInstanceId)
            .ThenBy(x => x.SourceEntityId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var targets = rows
            .Select(x => new MaterializationTarget(
                x.SourceEntityId, x.ProjectId, x.DocumentId, x.TableInstanceId,
                x.PeriodKeyValue, x.PeriodStart, x.PeriodEnd, x.TimeZoneId, x.State, x.TableDefId))
            .ToList();
        if (fieldMapId is not null)
        {
            return targets;
        }

        await AddBindingTargetsAsync(
                db, targets, sourceEntityId, projectId, periodKeys, periodEndNotBefore, periodStartNotAfter, documentId, ct)
            .ConfigureAwait(false);

        return targets;
    }

    /// <summary>
    /// ✎ D-603: адресати прив'язок комірок (<c>ext.CellSourceBinding</c>) — ОДИН на (сутність, проєкт, період, таблиця):
    /// найменший екземпляр таблиці періоду; його задача згортає прив'язки для всіх документів (<see cref="MaterializeTask.CellBindings"/>).
    /// </summary>
    /// <remarks>
    /// ⚠ Окремим запитом, а не третьою гілкою <c>UNION ALL</c>: гілки мапінгів дають адресата на КОЖЕН екземпляр і
    /// стелю <c>limit</c> — тисяча документів під прив'язкою з'їла б стелю мапінгів, а прив'язкам і так потрібна одна
    /// задача на таблицю. Якір прив'язки — будь-який активний мапінг тега, зокрема «сирий» (<c>TargetRowKey NULL</c>,
    /// D-118), якого гілки мапінгів не бачать. Адресат, що вже є (мапінги в ту саму таблицю), лише отримує позначку.
    /// </remarks>
    private static async Task AddBindingTargetsAsync(
        EcrDbContext db,
        List<MaterializationTarget> targets,
        int? sourceEntityId,
        int? projectId,
        IReadOnlyCollection<int>? periodKeys,
        DateOnly? periodEndNotBefore,
        DateOnly? periodStartNotAfter,
        long? documentId,
        CancellationToken ct,
        List<int>? bindingIds = null)
    {
        var bindings = db.CellSourceBindings.AsNoTracking().Where(b => b.IsActive);
        if (bindingIds is not null)
        {
            bindings = bindings.Where(b => bindingIds.Contains(b.Id));
        }

        var bound =
            from b in bindings
            join m in db.EntityFieldMaps.AsNoTracking() on b.EntityFieldMapId equals m.Id
            where m.IsActive
            join t in db.TableInstances.AsNoTracking().OriginalOnly() on b.TableDefId equals t.TableDefId
            join d in db.Documents.AsNoTracking() on t.DocumentId equals d.Id
            join p in db.Periods.AsNoTracking()
                on new { d.ProjectId, t.PeriodKeyValue } equals new { p.ProjectId, p.PeriodKeyValue }
            join project in db.Projects.AsNoTracking() on d.ProjectId equals project.Id
            where documentId == null || t.DocumentId == documentId
            select new
            {
                m.SourceEntityId,
                d.ProjectId,
                TableInstanceId = t.Id,
                t.TableDefId,
                t.PeriodKeyValue,
                p.PeriodStart,
                p.PeriodEnd,
                project.TimeZoneId,
                p.State,
            };

        if (sourceEntityId is { } entity)
        {
            bound = bound.Where(x => x.SourceEntityId == entity);
        }

        if (projectId is { } projectFilter)
        {
            bound = bound.Where(x => x.ProjectId == projectFilter);
        }

        if (periodKeys is not null)
        {
            var keys = periodKeys.ToList();
            bound = bound.Where(x => keys.Contains(x.PeriodKeyValue));
        }

        if (periodEndNotBefore is { } endFrom)
        {
            bound = bound.Where(x => x.PeriodEnd >= endFrom);
        }

        if (periodStartNotAfter is { } startTo)
        {
            bound = bound.Where(x => x.PeriodStart <= startTo);
        }

        var groups = await bound
            .GroupBy(x => new
            {
                x.SourceEntityId, x.ProjectId, x.TableDefId, x.PeriodKeyValue, x.PeriodStart, x.PeriodEnd, x.TimeZoneId, x.State,
            })
            .Select(g => new
            {
                g.Key.SourceEntityId,
                g.Key.ProjectId,
                g.Key.TableDefId,
                g.Key.PeriodKeyValue,
                g.Key.PeriodStart,
                g.Key.PeriodEnd,
                g.Key.TimeZoneId,
                g.Key.State,
                TableInstanceId = g.Min(x => x.TableInstanceId),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (groups.Count == 0)
        {
            return;
        }

        var ids = groups.Select(g => g.TableInstanceId).Distinct().ToList();
        var periods = groups.Select(g => g.PeriodKeyValue).Distinct().ToList();
        var documents = await db.TableInstances
            .AsNoTracking()
            .Where(t => periods.Contains(t.PeriodKeyValue) && ids.Contains(t.Id))
            .Select(t => new { t.Id, t.DocumentId })
            .ToDictionaryAsync(t => t.Id, t => t.DocumentId, ct)
            .ConfigureAwait(false);

        foreach (var g in groups)
        {
            var at = targets.FindIndex(t => t.SourceEntityId == g.SourceEntityId && t.TableInstanceId == g.TableInstanceId);
            if (at >= 0)
            {
                targets[at] = targets[at] with { HasBindings = true };
                continue;
            }

            if (documents.TryGetValue(g.TableInstanceId, out var ofTable))
            {
                targets.Add(new MaterializationTarget(
                    g.SourceEntityId, g.ProjectId, ofTable, g.TableInstanceId, g.PeriodKeyValue,
                    g.PeriodStart, g.PeriodEnd, g.TimeZoneId, g.State, g.TableDefId, HasBindings: true));
            }
        }
    }

    /// <summary>The targets of open months, and of closed ones open for some document: the job itself leaves the other documents alone (F425).</summary>
    private static async Task<List<MaterializationTarget>> KeepOpenAsync(
        EcrDbContext db, List<MaterializationTarget> targets, DateTime now, CancellationToken ct)
    {
        var closed = targets.Where(t => t.State == PeriodState.Closed).ToList();
        HashSet<(int, int)> open = [];
        if (closed.Count > 0)
        {
            var projects = closed.Select(t => t.ProjectId).Distinct().ToList();
            open = (await (
                        from x in db.OpenForDocument(now)
                        join d in db.Documents.AsNoTracking() on x.DocumentId equals d.Id
                        where projects.Contains(d.ProjectId)
                        select new { d.ProjectId, x.PeriodKeyValue })
                    .Distinct()
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                .Select(x => (x.ProjectId, x.PeriodKeyValue))
                .ToHashSet();
        }

        return targets.FindAll(t => t.State is PeriodState.Open or PeriodState.Grace
                                    || (t.State == PeriodState.Closed && open.Contains((t.ProjectId, t.PeriodKey))));
    }

    /// <summary>The open months in which these cell bindings of one table have a window, the newest first.</summary>
    /// <param name="db">Context.</param>
    /// <param name="bindingIds">Bindings.</param>
    /// <param name="now">Now.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<List<MaterializationTarget>> FindOpenOfBindingsAsync(
        EcrDbContext db, IReadOnlyCollection<int> bindingIds, DateTime now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(bindingIds);

        var ids = bindingIds.ToList();
        var months = await (
                from b in db.CellSourceBindings.AsNoTracking()
                where ids.Contains(b.Id)
                join c in db.ColumnDefs.AsNoTracking() on b.ColumnDefId equals c.Id
                select c.IsMonthColumn ? c.MonthNumber : null)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        List<MaterializationTarget> targets = [];
        await AddBindingTargetsAsync(db, targets, null, null, null, null, null, documentId: null, ct, ids).ConfigureAwait(false);

        // A month column outside the period has no window there: the rule of the job itself.
        return [.. (await KeepOpenAsync(db, targets, now, ct).ConfigureAwait(false))
            .Where(t => months.Exists(m => CellWindowRule.Resolve(t.PeriodStart, t.PeriodEnd, m, spec: null, TimeZoneInfo.Utc) is not null))
            .OrderByDescending(t => t.PeriodKey)];
    }

    /// <summary>The open months into which a field mapping writes, by itself or through its cell bindings, the newest first.</summary>
    /// <param name="db">Context.</param>
    /// <param name="fieldMapId">Mapping.</param>
    /// <param name="collectedInItOnly">
    /// Only the months whose window reaches between the first and the last point in the declared unit of the source. The window is that of the
    /// binding: one from the 26th to the 26th has points of the month before.
    /// </param>
    /// <param name="now">Now.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<List<MaterializationTarget>> FindOpenOfFieldMapAsync(
        EcrDbContext db, int fieldMapId, bool collectedInItOnly, DateTime now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);

        var all = await FindAsync(db, null, null, null, null, null, ct, fieldMapId: fieldMapId).ConfigureAwait(false);
        var found = await KeepOpenAsync(db, all, now, ct).ConfigureAwait(false);
        var reads = found.ConvertAll(t => (Target: t, Window: t.UtcBounds()));
        var bindings = await (
                from b in db.CellSourceBindings.AsNoTracking()
                where b.EntityFieldMapId == fieldMapId && b.IsActive
                join c in db.ColumnDefs.AsNoTracking() on b.ColumnDefId equals c.Id
                select new { Binding = b, Month = c.IsMonthColumn ? c.MonthNumber : null })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (bindings.Count > 0)
        {
            var bound = await FindOpenOfBindingsAsync(db, [.. bindings.Select(b => b.Binding.Id)], now, ct).ConfigureAwait(false);
            found.AddRange(bound);
            reads.AddRange(
                from t in bound
                from b in bindings
                where b.Binding.TableDefId == t.TableDefId
                let window = WindowOf(t, b.Binding, b.Month)
                where window != null
                select (t, window.Value));
        }

        if (collectedInItOnly && reads.Count > 0)
        {
            // Bounded by the windows of the open months: the archive of a field can hold years of points.
            var start = reads.Min(r => r.Window.StartUtc);
            var span = await (
                    from m in db.EntityFieldMaps.AsNoTracking()
                    where m.Id == fieldMapId
                    join p in db.RawDataPoints.AsNoTracking()
                        on new { m.SourceEntityId, Path = m.SourceField } equals new { p.SourceEntityId, Path = p.SourcePath }
                    where p.Timestamp >= start && p.UnitId == m.SourceUnitId
                    group p by p.SourceEntityId into g
                    select new { First = g.Min(p => p.Timestamp), Last = g.Max(p => p.Timestamp) })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            found = span is null
                ? []
                : [.. reads.Where(r => r.Window.StartUtc <= span.Last && span.First < r.Window.EndUtc).Select(r => r.Target).Distinct()];
        }

        return [.. found.OrderByDescending(t => t.PeriodKey)];
    }

    /// <summary>
    /// The window of a bound cell in the month of the target; <c>null</c> - it has none there. A cell without a month column goes by the month of
    /// the period, as in the job. A row changed past the domain has the month of the calendar: the job itself tells what is wrong with it.
    /// </summary>
    private static Domain.Entities.Documents.Period.UtcRange? WindowOf(MaterializationTarget target, CellSourceBinding binding, int? columnMonth)
    {
        var oneMonth = target.PeriodStart.Year == target.PeriodEnd.Year && target.PeriodStart.Month == target.PeriodEnd.Month;
        var zone = Domain.ValueObjects.SiteTimeZone.Create(target.TimeZoneId).ToTimeZoneInfo();
        CellWindowSpec? spec;
        try
        {
            spec = binding.Window;
        }
        catch (DomainException)
        {
            spec = null;
        }

        return CellWindowRule.Resolve(
            target.PeriodStart, target.PeriodEnd, columnMonth ?? (oneMonth ? target.PeriodStart.Month : null), spec, zone);
    }

    /// <summary>
    /// Лишає адресатів закритих періодів лише тоді, коли в сутності є сирі точки
    /// в межах періоду; решту адресатів повертає без змін.
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="targets">Адресати.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Для <c>Closed</c> задача нічого не пише, а лише лишає рядок
    /// <c>SkippedPeriodClosed</c> у журналі покриття. Без точок цей рядок — шум:
    /// активація проєкту з минулими періодами дала б по рядку на кожну пару
    /// «сутність × закритий період» і сховала б справжні пропуски.
    /// <para>
    /// ⚠ Межі — <see cref="MaterializationTarget.UtcBounds"/>, тобто
    /// <c>Period.UtcBounds</c> у поясі проєкту, як у
    /// <c>MaterializeCollectedDataJob</c>; власної арифметики меж тут немає.
    /// </para>
    /// <para>
    /// ⛔ ОДИН запит з ОДНИМ параметром: пари «сутність × період» разом із межами
    /// йдуть JSON-масивом через <c>OPENJSON</c> (як у <c>RuleCoverageReader</c>,
    /// <c>MethodologyStore</c>), на кожну — <c>EXISTS</c> по
    /// <c>ext.RawDataPoint</c>. Попередня форма (гілка <c>EXISTS</c> на період,
    /// зведені <c>UNION ALL</c>) несла 5 параметрів на закритий період і текст,
    /// що ріс лінійно, — активація проєкту з сотнями минулих періодів
    /// наближалася до ліміту SQL Server у 2100 параметрів.
    /// </para>
    /// </remarks>
    public static async Task<List<MaterializationTarget>> KeepClosedWithRawPointsAsync(
        EcrDbContext db,
        IReadOnlyList<MaterializationTarget> targets,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(targets);

        var closed = targets.Where(t => t.State == Domain.Enums.PeriodState.Closed).ToList();
        if (closed.Count == 0)
        {
            return [.. targets];
        }

        // ⚠ Мітки часу — рядком ISO без `Z`: `datetime2` у `OPENJSON ... WITH`
        // не приймає суфікс зони. Межі й так UTC (`Period.UtcBounds`).
        var boundsByPeriod = closed
            .GroupBy(t => (t.ProjectId, t.PeriodKey))
            .ToDictionary(g => g.Key, g => g.First().UtcBounds());

        var pairs = closed
            .Select(t => (t.SourceEntityId, t.ProjectId, t.PeriodKey))
            .Distinct()
            .Select(pair =>
            {
                var bounds = boundsByPeriod[(pair.ProjectId, pair.PeriodKey)];

                return new
                {
                    e = pair.SourceEntityId,
                    p = pair.ProjectId,
                    k = pair.PeriodKey,
                    s = bounds.StartUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture),
                    t = bounds.EndUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture),
                };
            })
            .ToList();

        var pairsJson = new SqlParameter("@pairs", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(pairs) };

        // ⚠ Результат обмежений входом (не більше рядка на пару), а не `Take`:
        // `Take` без `OrderBy` над сирим SQL дає попередження EF, а порядок тут
        // не має значення. Параметр — `SqlParameter`, тексту з даних у запиті немає.
        // ⚠ R2a: EXISTS іде від МАТЕРІАЛІЗОВАНИХ мапінгів сутності (ті самі умови, що у FindAsync) і
        // б'є в UQ_RawDataPoint за (SourceEntityId, SourcePath) — раніше діапазон часу без шляху читав
        // усю історію сутності. Точка немапленого шляху матеріалізації не дає, тож для фільтра «є що
        // матеріалізувати» вона й не потрібна.
        // ✎ D-603: «матеріалізований» — і мапінг-якір чинної прив'язки комірки (значення PI закритого періоду
        // зберігається, відповідь 11).
        // One pair at a time, each step by a key: the paths of its entity, for each path its first point in the period. TOP (1) in an APPLY
        // keeps that order. As an EXISTS over a join the server could first work out the points of every mapped path of every entity, once for all
        // pairs, however few were asked for. The times have the type of the column, so that they are part of the search. The key of the points has no
        // name here: one key only serves entity + path + time, and its index may be made anew under another name (RawDataReader, plan R2b).
        var hits = await db.Database
            .SqlQueryRaw<RawPointHit>("""
                SELECT b.SourceEntityId, b.ProjectId, b.PeriodKey
                FROM OPENJSON(@pairs)
                     WITH (SourceEntityId int '$.e',
                           ProjectId int '$.p',
                           PeriodKey int '$.k',
                           StartUtc datetime2(3) '$.s',
                           EndUtc datetime2(3) '$.t') AS b
                CROSS APPLY (SELECT TOP (1) m.Id
                               FROM ext.EntityFieldMap AS m WITH (FORCESEEK (UQ_EntityFieldMap (SourceEntityId)))
                              CROSS APPLY (SELECT TOP (1) r.Id
                                             FROM ext.RawDataPoint AS r WITH (FORCESEEK)
                                            WHERE r.SourceEntityId = m.SourceEntityId
                                              AND r.SourcePath = m.SourceField
                                              AND r.[Timestamp] >= b.StartUtc
                                              AND r.[Timestamp] < b.EndUtc) AS point
                              WHERE m.SourceEntityId = b.SourceEntityId
                                AND m.IsActive = 1
                                AND ((m.TargetRowKey IS NOT NULL AND m.TargetColumnDefId IS NOT NULL)
                                     OR EXISTS (SELECT 1 FROM ext.CellSourceBinding AS cb WITH (FORCESEEK (IX_CellSourceBinding_Map (EntityFieldMapId)))
                                                 WHERE cb.EntityFieldMapId = m.Id AND cb.IsActive = 1))) AS hit
                """,
                pairsJson)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var found = hits
            .Select(h => (h.SourceEntityId, h.ProjectId, h.PeriodKey))
            .ToHashSet();

        return [.. targets.Where(t => t.State != Domain.Enums.PeriodState.Closed
                                      || found.Contains((t.SourceEntityId, t.ProjectId, t.PeriodKey)))];
    }

    /// <summary>Сутність, у якої є сирі точки в межах періоду проєкту.</summary>
    internal sealed class RawPointHit
    {
        public int SourceEntityId { get; init; }

        public int ProjectId { get; init; }

        public int PeriodKey { get; init; }
    }

    /// <summary>
    /// Enqueues one job per source entity, project, period and table; the job goes over the documents itself.
    /// </summary>
    /// <param name="jobs">Scheduler.</param>
    /// <param name="targets">Targets.</param>
    /// <param name="range">
    /// The collected interval (the fold goes by the bounds of the PERIOD, <c>D16-03</c>; only the cell bindings of the
    /// neighbouring periods look at it); <c>null</c> - the bounds of the period.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ One job per document put 600-1,200 jobs per entity and run into the lane people's jobs wait in, and the next run put
    /// them all again. The queue merges a job that has not started with the same one asked for again: both would write the
    /// same values, because the fold reads the raw layer when the job runs.
    /// </remarks>
    public static async Task EnqueueAsync(
        IBackgroundJobScheduler jobs,
        IEnumerable<MaterializationTarget> targets,
        (DateTime From, DateTime To)? range,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(targets);

        // GroupBy keeps the order of the targets: the newest period first.
        var items = targets
            .GroupBy(t => (t.SourceEntityId, t.ProjectId, t.PeriodKey, t.TableDefId))
            .Select(group =>
            {
                var first = group.MinBy(t => t.TableInstanceId)!;
                return Item(first, range, group.Any(t => t.HasBindings), first.TableDefId);
            })
            .ToList();
        await PutAsync(jobs, items, ct).ConfigureAwait(false);
    }

    /// <summary>One job per target, for its table instance only: a sheet of ONE document came back to work.</summary>
    /// <param name="jobs">Scheduler.</param>
    /// <param name="targets">Targets.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task EnqueueOfInstancesAsync(
        IBackgroundJobScheduler jobs, IEnumerable<MaterializationTarget> targets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(targets);

        return PutAsync(jobs, [.. targets.Select(t => Item(t, range: null, t.HasBindings, tableDefId: null))], ct);
    }

    private static (string TargetKey, object? Payload) Item(
        MaterializationTarget target, (DateTime From, DateTime To)? range, bool bindings, int? tableDefId)
    {
        // Whole days, so that the runs of one day ask for the same interval and merge; wider only.
        var (from, to) = range is { } asked
            ? (asked.From.Date, asked.To == asked.To.Date ? asked.To : asked.To.Date.AddDays(1))
            : (target.UtcBounds().StartUtc, target.UtcBounds().EndUtc);

        // ⛔ The interval is a part of the key for cell bindings only: it decides which neighbouring periods are folded, and
        // a job merged into one with another interval would leave those as they were, without a word.
        var key = string.Create(
            CultureInfo.InvariantCulture,
            $"materialize:{target.SourceEntityId}:{target.ProjectId}:{target.PeriodKey}:")
            + (tableDefId is { } table
                ? string.Create(CultureInfo.InvariantCulture, $"t{table}")
                : string.Create(CultureInfo.InvariantCulture, $"i{target.TableInstanceId}"))
            + (bindings ? string.Create(CultureInfo.InvariantCulture, $":{from:yyyyMMddHH}-{to:yyyyMMddHH}") : string.Empty);

        return (key, new MaterializeTask(
            target.SourceEntityId, target.ProjectId, target.DocumentId, target.TableInstanceId, target.PeriodKey,
            from, to, bindings, tableDefId));
    }

    private static async Task PutAsync(
        IBackgroundJobScheduler jobs, List<(string TargetKey, object? Payload)> items, CancellationToken ct)
    {
        if (items.Count == 0)
        {
            return;
        }

        if (jobs.EnqueuesInBatch)
        {
            await jobs.EnqueueCoalescedManyAsync<IMaterializeCollectedDataJob>(items, ct).ConfigureAwait(false);
            return;
        }

        foreach (var (targetKey, payload) in items)
        {
            await jobs.EnqueueCoalescedAsync<IMaterializeCollectedDataJob>(targetKey, payload, ct).ConfigureAwait(false);
        }
    }
}
