using Ecr.Application.Permits.Dto;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IPermitStore"/> над <see cref="EcrDbContext"/> (Permits, PM-04).</summary>
public sealed class PermitStore(EcrDbContext db) : IPermitStore
{
    /// <summary>Скільки чекати замка номера, мс: той, хто його тримає, лише читає заголовки й пише один запис.</summary>
    private const int NumberLockTimeoutMs = LockWaitGuard.LockTimeoutMs;

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, PermitRowStat>> RowStatsAsync(
        int permitFieldDefId, int? totalFieldDefId, IReadOnlyCollection<long>? permitIds, CancellationToken ct)
    {
        // Рядок таблиці належить дозволу значенням поля композиції; видалені логічно рядки не рахуються.
        var parents = db.RegistryValues.AsNoTracking()
            .Where(v => v.RegistryFieldDefId == permitFieldDefId && v.ValueRefEntryId != null && !v.Entry!.IsDeleted);
        if (permitIds is not null)
        {
            var wanted = permitIds.ToList();
            parents = parents.Where(v => wanted.Contains(v.ValueRefEntryId!.Value));
        }

        var counts = await parents
            .GroupBy(v => v.ValueRefEntryId!.Value)
            .Select(g => new { Permit = g.Key, Count = g.Count() })
            .ToListAsync(ct).ConfigureAwait(false);

        var totals = new Dictionary<long, decimal>();
        if (totalFieldDefId is { } totalField && counts.Count > 0)
        {
            var sums = await parents
                .Join(
                    db.RegistryValues.AsNoTracking().Where(v => v.RegistryFieldDefId == totalField && v.ValueNumeric != null),
                    parent => parent.RegistryEntryId,
                    total => total.RegistryEntryId,
                    (parent, total) => new { Permit = parent.ValueRefEntryId!.Value, total.ValueNumeric })
                .GroupBy(x => x.Permit)
                .Select(g => new { Permit = g.Key, Sum = g.Sum(x => x.ValueNumeric!.Value) })
                .ToListAsync(ct).ConfigureAwait(false);
            totals = sums.ToDictionary(s => s.Permit, s => s.Sum);
        }

        return counts.ToDictionary(
            c => c.Permit,
            c => new PermitRowStat(c.Count, totalFieldDefId is null ? null : totals.GetValueOrDefault(c.Permit)));
    }

    /// <inheritdoc />
    public async Task<PermitUsagePage> FindUsagesAsync(
        long permitId, IReadOnlyCollection<int>? projectIds, int? periodKey, int take, CancellationToken ct, bool withPlaces = false,
        IReadOnlyCollection<PermitPlace>? only = null)
    {
        var projects = projectIds?.ToList();
        var onlyKeys = KeysOf(only?.Where(p => !p.InArchive));
        var onlyArchived = KeysOf(only?.Where(p => p.InArchive));
        var onlySegments = only?.Select(p => p.SegmentId).OfType<int>().Distinct().Select(id => (long)id).ToList();

        var tables = await PermitHistoryUsage.TablesOfEntriesAsync(db, [permitId], ct).ConfigureAwait(false);
        var entries = PermitHistoryUsage.Entries([permitId]);

        // An archived month is not in the live tables: its cells, parts and rows are asked for in arc.* and added below.
        // Its cells have no index by permit, so for chosen places it is scanned only if one of them is there.
        var archivedMonths = onlySegments is { Count: 0 }
            ? []
            : await ArchivedEntryUsage.SegmentMonthsAsync(db, permitId, periodKey, tables, ct).ConfigureAwait(false);
        var archivedSegments = archivedMonths.Select(m => m.SegmentId).Distinct().ToList();
        List<long> archivedHeaders = periodKey is { } archivedKey
            ? await ArchivedEntryUsage.HeaderDocumentsAsync(db, permitId, archivedKey, ct).ConfigureAwait(false)
            : [];
        var archived = onlyArchived == NoKeys
            ? ArchivedEntryUsage.EntryPlaces.None
            : await ArchivedEntryUsage.PlacesAsync(db, permitId, projects, periodKey, tables, take, withPlaces, onlyArchived, ct).ConfigureAwait(false);
        var archivedPlaces = archived.Documents;

        // Шапка: поле Lookup документа з дозволом. Періоду в шапки немає - з фільтром періоду беруться документи, що мають у ньому таблиці.
        var headerQuery =
            from v in db.DocumentHeaderValues.AsNoTracking()
            where v.ValueRegistryEntryId == permitId
            join f in db.HeaderFieldDefs.AsNoTracking() on v.HeaderFieldDefId equals f.Id
            join d in db.Documents.AsNoTracking() on v.DocumentId equals d.Id
            where projects == null || projects.Contains(d.ProjectId)
            where periodKey == null
                  || EF.Parameter(archivedHeaders).Contains(d.Id)
                  || db.TableInstances.Any(t => t.DocumentId == d.Id && t.PeriodKeyValue == periodKey)
            join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
            select new
            {
                DocumentId = d.Id,
                DocumentKey = d.BusinessKey,
                d.ProjectId,
                ProjectCode = p.Code,
                FieldCode = f.Code,
                FieldLabel = f.LabelL10n,
            };

        // Рядок таблиці: комірка колонки Lookup з дозволом; логічно видалені рядки не рахуються.
        var cellQuery =
            from c in db.CellValues.AsNoTracking()
            where c.ValueRegistryEntryId == permitId && (periodKey == null || c.PeriodKeyValue == periodKey)
            join r in SoughtRows.ById(db)
                on new { c.PeriodKeyValue, Id = c.TableRowId } equals new { r.PeriodKeyValue, r.Id }
            where !r.IsDeleted
            join ti in SoughtRows.TablesById(db)
                on new { r.PeriodKeyValue, Id = r.TableInstanceId } equals new { ti.PeriodKeyValue, ti.Id }
            join d in db.Documents.AsNoTracking() on ti.DocumentId equals d.Id
            where projects == null || projects.Contains(d.ProjectId)
            join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
            join col in db.ColumnDefs.AsNoTracking() on c.ColumnDefId equals col.Id
            join table in db.TableDefs.AsNoTracking() on ti.TableDefId equals table.Id
            join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
            select new
            {
                DocumentId = d.Id,
                DocumentKey = d.BusinessKey,
                d.ProjectId,
                ProjectCode = p.Code,
                PeriodKey = c.PeriodKeyValue,
                SheetCode = sheet.Code,
                SheetName = sheet.NameL10n,
                TableCode = table.Code,
                TableName = table.NameL10n,
                RowKey = r.RowKeyValue,
                RowId = r.Id,
                RowOrdinal = r.Ordinal,
                ColumnDefId = col.Id,
                FieldCode = col.Code,
                FieldLabel = col.HeaderL10n,
            };

        // ⛔ B56: історія дозволів (j) — пізніший дозвіл «з дати» (doc.PermitSegment) і частина місяця (doc.CellPermitPart) — теж
        // використання документом, хоч у полі чи комірці його немає. Рахується ДОКУМЕНТ, а не сегмент: кілька сегментів чи частин
        // одного документа — один документ (UNION у SQL). Видалені логічно рядки не рахуються (PermitHistoryUsage).
        // Сегмент логічний (без періоду) — з фільтром періоду береться документ, що має таблиці в цьому періоді, і лише
        // сегмент, чинний не пізніше кінця періоду (ValidFrom <= Period.PeriodEnd проєкту), а сегмент рядка — лише якщо рядок
        // живий САМЕ в цьому періоді (як комірки; LiveSegmentsIn); частина належить місяцю — фільтр за її періодом.
        // ⛔ B128: сегмент чинний до дня перед наступним сегментом ТІЄЇ Ж цілі (шкала PermitTimeline). Під фільтром періоду він
        // рахується, лише якщо чинний бодай частково в періоді: ValidFrom <= PeriodEnd І немає наступного сегмента цілі з
        // ValidFrom <= PeriodStart (інакше він закінчився до початку періоду). «Та сама ціль» — як UQ_PermitSegment_Header/_Row:
        // шапка — документ + поле; рядок — документ + таблиця + копія аркуша + ключ рядка + колонка (рівність з NULL — як у C#).
        var liveSegments = periodKey is { } period
            ? PermitHistoryUsage.LiveSegmentsIn(db, tables, entries, period)
            : PermitHistoryUsage.LiveSegments(db, tables, entries);
        var segmentRows =
            from s in liveSegments.Union(db.PermitSegments.Where(a => EF.Parameter(archivedSegments).Contains(a.Id)))
            where s.RegistryEntryId == permitId
            join d in db.Documents.AsNoTracking() on s.DocumentId equals d.Id
            where projects == null || projects.Contains(d.ProjectId)
            where periodKey == null
                  || EF.Parameter(archivedSegments).Contains(s.Id)
                  || ((db.TableInstances.Any(t => t.DocumentId == d.Id && t.PeriodKeyValue == periodKey)
                       || (s.HeaderFieldDefId != null && EF.Parameter(archivedHeaders).Contains(d.Id)))
                      && db.Periods.Any(p => p.ProjectId == d.ProjectId && p.PeriodKeyValue == periodKey
                          && s.ValidFrom <= p.PeriodEnd
                          && !db.PermitSegments.Any(n =>
                              n.DocumentId == s.DocumentId && n.HeaderFieldDefId == s.HeaderFieldDefId
                              && n.TableDefId == s.TableDefId && n.SheetCopyId == s.SheetCopyId
                              && n.RowKey == s.RowKey && n.ColumnDefId == s.ColumnDefId
                              && n.ValidFrom > s.ValidFrom && n.ValidFrom <= p.PeriodStart)))
            join pr in db.Projects.AsNoTracking() on d.ProjectId equals pr.Id
            select new
            {
                Id = (long)s.Id,
                DocumentId = d.Id,
                DocumentKey = d.BusinessKey,
                d.ProjectId,
                ProjectCode = pr.Code,
                PeriodKey = (int?)null,
                s.HeaderFieldDefId,
                s.TableDefId,
                s.RowKey,
                s.ColumnDefId,
                s.ValidFrom,
            };
        var partRows =
            from part in PermitHistoryUsage.LiveParts(db, tables, entries)
            where part.RegistryEntryId == permitId && (periodKey == null || part.PeriodKeyValue == periodKey)
            join d in db.Documents.AsNoTracking() on part.DocumentId equals d.Id
            where projects == null || projects.Contains(d.ProjectId)
            join pr in db.Projects.AsNoTracking() on d.ProjectId equals pr.Id
            select new
            {
                part.Id,
                DocumentId = d.Id,
                DocumentKey = d.BusinessKey,
                d.ProjectId,
                ProjectCode = pr.Code,
                PeriodKey = (int?)part.PeriodKeyValue,
                HeaderFieldDefId = (int?)null,
                TableDefId = (int?)part.TableDefId,
                RowKey = (string?)part.RowKey,
                ColumnDefId = (int?)part.ColumnDefId,
                ValidFrom = part.DayFrom,
            };

        var counted = new PermitUsageDto(permitId, 0, 0, false, []);
        if (onlySegments is not null)
        {
            var keys = ArchivedEntryUsage.Keys(db, onlyKeys!);
            cellQuery = cellQuery.Where(x => keys.Any(
                k => k.DocumentId == x.DocumentId && k.PeriodKey == x.PeriodKey && k.ColumnDefId == x.ColumnDefId));
            partRows = partRows.Where(x => keys.Any(
                k => k.DocumentId == x.DocumentId && k.PeriodKey == x.PeriodKey && k.ColumnDefId == x.ColumnDefId));
            segmentRows = segmentRows.Where(x => x.HeaderFieldDefId != null || EF.Parameter(onlySegments).Contains(x.Id));
        }
        else
        {
            var historyDocuments = segmentRows.Select(x => x.DocumentId).Union(partRows.Select(x => x.DocumentId));
            var links = await headerQuery.CountAsync(ct).ConfigureAwait(false)
                        + await cellQuery.CountAsync(ct).ConfigureAwait(false)
                        + archivedPlaces.Where(a => !a.IsPart).Sum(a => a.Places);
            var documentCount = await CountWithAsync(
                headerQuery.Select(x => x.DocumentId).Union(cellQuery.Select(x => x.DocumentId)).Union(historyDocuments),
                [.. archivedPlaces.Select(a => a.DocumentId).Distinct()], ct).ConfigureAwait(false);
            var historyDocumentCount = await CountWithAsync(
                historyDocuments, [.. archivedPlaces.Where(a => a.IsPart).Select(a => a.DocumentId).Distinct()], ct).ConfigureAwait(false);
            var historyLinks = await segmentRows.CountAsync(ct).ConfigureAwait(false)
                               + await partRows.CountAsync(ct).ConfigureAwait(false)
                               + archivedPlaces.Where(a => a.IsPart).Sum(a => a.Places);
            counted = new PermitUsageDto(permitId, documentCount, links, links + historyLinks > take, [], historyDocumentCount, historyLinks);
        }

        if (withPlaces && counted.Truncated)
        {
            // The header by the questions above, as they know which month it is in force in; the archive as it was counted above.
            List<PermitPlace> all =
            [
                .. (await headerQuery.GroupBy(x => x.DocumentId).Select(g => new { Document = g.Key, Uses = g.Count() })
                        .ToListAsync(ct).ConfigureAwait(false))
                    .Select(g => new PermitPlace(permitId, g.Document, null, null, Uses: g.Uses)),
                .. (await segmentRows.Where(x => x.HeaderFieldDefId != null).GroupBy(x => x.DocumentId)
                        .Select(g => new { Document = g.Key, Uses = g.Count() }).ToListAsync(ct).ConfigureAwait(false))
                    .Select(g => new PermitPlace(permitId, g.Document, null, null, IsHistory: true, g.Uses)),
                .. (await CellPlaces([permitId]).Where(u => periodKey == null || u.Period == periodKey)
                        .GroupBy(u => new { u.Document, u.Period, u.Column })
                        .Select(g => new { g.Key.Document, g.Key.Period, g.Key.Column, Uses = g.Count() }).ToListAsync(ct).ConfigureAwait(false))
                    .Select(g => new PermitPlace(permitId, g.Document, g.Period, g.Column, Uses: g.Uses)),
                .. archived.Columns.Select(a => new PermitPlace(permitId, a.DocumentId, a.PeriodKey, a.ColumnDefId, a.IsPart, a.Places, InArchive: true)),
                .. await RowHistoryPlacesAsync(permitId, periodKey, tables, archivedMonths, ct).ConfigureAwait(false),
            ];
            await LeaveProjectsAsync(all, projects, ct).ConfigureAwait(false);
            return new PermitUsagePage(
                counted, [], [], [],
                await WithColumnsAsync(
                    all, all.Where(p => p.IsHistory).Select(p => (p.DocumentId, p.PeriodKey, p.ColumnDefId)), tables, ct).ConfigureAwait(false));
        }

        var headers = await headerQuery
            .OrderBy(x => x.DocumentId).ThenBy(x => x.FieldCode)
            .Take(take).ToListAsync(ct).ConfigureAwait(false);
        var cells = await cellQuery
            .OrderBy(x => x.DocumentId).ThenBy(x => x.PeriodKey).ThenBy(x => x.SheetCode).ThenBy(x => x.TableCode)
            .ThenBy(x => x.RowOrdinal).ThenBy(x => x.RowKey).ThenBy(x => x.FieldCode).ThenBy(x => x.RowId)
            .Take(take).ToListAsync(ct).ConfigureAwait(false);
        var places = archived.First.Where(a => !a.IsPart).ToList();
        if (places.Count > 0)
        {
            var tableIds = places.Select(a => a.TableDefId).Distinct().ToList();
            var columnIds = places.Select(a => a.ColumnDefId).Distinct().ToList();
            var placeTables = await (from table in db.TableDefs.AsNoTracking()
                                     where tableIds.Contains(table.Id)
                                     join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                                     select new { table.Id, TableName = table.NameL10n, SheetName = sheet.NameL10n })
                .ToDictionaryAsync(t => t.Id, ct).ConfigureAwait(false);
            var labels = await db.ColumnDefs.AsNoTracking().Where(c => columnIds.Contains(c.Id))
                .Select(c => new { c.Id, c.HeaderL10n }).ToDictionaryAsync(c => c.Id, c => c.HeaderL10n, ct).ConfigureAwait(false);
            cells.AddRange(places.Select(a => new
            {
                a.DocumentId,
                a.DocumentKey,
                a.ProjectId,
                a.ProjectCode,
                a.PeriodKey,
                a.SheetCode,
                placeTables[a.TableDefId].SheetName,
                a.TableCode,
                placeTables[a.TableDefId].TableName,
                a.RowKey,
                RowId = a.Id,
                RowOrdinal = a.Ordinal,
                a.ColumnDefId,
                a.FieldCode,
                FieldLabel = labels[a.ColumnDefId],
            }));
        }

        // ⛔ B128c: рядки історії — сторінка з кожного джерела (як шапка й комірки), підписи — трьома пакетними запитами за
        // Id полів/колонок/таблиць сторінки (без N+1).
        var history = (await segmentRows
                .OrderBy(x => x.DocumentId).ThenBy(x => x.ValidFrom).ThenBy(x => x.Id)
                .Take(take).ToListAsync(ct).ConfigureAwait(false))
            .Concat(await partRows
                .OrderBy(x => x.DocumentId).ThenBy(x => x.PeriodKey).ThenBy(x => x.ValidFrom).ThenBy(x => x.Id)
                .Take(take).ToListAsync(ct).ConfigureAwait(false))
            .ToList();
        history.AddRange(archived.First.Where(a => a.IsPart).Select(a => new
        {
            a.Id,
            a.DocumentId,
            a.DocumentKey,
            a.ProjectId,
            a.ProjectCode,
            PeriodKey = (int?)a.PeriodKey,
            HeaderFieldDefId = (int?)null,
            TableDefId = (int?)a.TableDefId,
            RowKey = (string?)a.RowKey,
            ColumnDefId = (int?)a.ColumnDefId,
            ValidFrom = a.ValidFrom!.Value,
        }));

        var historyFieldIds = history.Where(x => x.HeaderFieldDefId != null).Select(x => x.HeaderFieldDefId!.Value).Distinct().ToList();
        var historyColumnIds = history.Where(x => x.ColumnDefId != null).Select(x => x.ColumnDefId!.Value).Distinct().ToList();
        var historyTableIds = history.Where(x => x.TableDefId != null).Select(x => x.TableDefId!.Value).Distinct().ToList();
        var historyFields = await db.HeaderFieldDefs.AsNoTracking().Where(f => historyFieldIds.Contains(f.Id))
                .Select(f => new { f.Id, f.Code, f.LabelL10n }).ToDictionaryAsync(f => f.Id, ct).ConfigureAwait(false);
        var historyColumns = await db.ColumnDefs.AsNoTracking().Where(c => historyColumnIds.Contains(c.Id))
                .Select(c => new { c.Id, c.Code, c.HeaderL10n }).ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);
        var historyTables = await (from table in db.TableDefs.AsNoTracking()
                     where historyTableIds.Contains(table.Id)
                     join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                     select new { table.Id, TableCode = table.Code, TableName = table.NameL10n, SheetCode = sheet.Code, SheetName = sheet.NameL10n })
                .ToDictionaryAsync(t => t.Id, ct).ConfigureAwait(false);

        // ⛔ B128c (S-4, F13): межі читання сегмента історії рядка перевіряються в періодах, де рядок ЖИВИЙ і сегмент ЧИННИЙ
        // (правило B128: ValidFrom <= PeriodEnd і немає наступного сегмента цілі з ValidFrom <= PeriodStart); з фільтром — лише
        // період фільтра (запит його вже так звузив). Одним запитом на сегменти сторінки.
        var rowSegmentIds = history.Where(x => x.PeriodKey == null && x.TableDefId != null).Select(x => (int)x.Id).ToList();
        var segmentPeriods = new Dictionary<long, List<int>>();
        if (periodKey is { } filter)
        {
            foreach (var id in rowSegmentIds)
            {
                segmentPeriods[id] = [filter];
            }
        }
        else if (rowSegmentIds.Count > 0)
        {
            var pairs = PermitHistoryUsage.Pairs(db, tables);
            var rows = SoughtRows.ByRowKey(db);
            var inForce = await (
                    from seg in db.PermitSegments.AsNoTracking()
                    where rowSegmentIds.Contains(seg.Id)
                    join d in db.Documents.AsNoTracking() on seg.DocumentId equals d.Id
                    from ti in db.TableInstances.AsNoTracking()
                    where ti.DocumentId == seg.DocumentId && ti.SheetCopyId == seg.SheetCopyId
                          && pairs.Any(t => t.ColumnDefId == seg.ColumnDefId && t.TableDefId == ti.TableDefId)
                          && rows.Any(r =>
                              r.PeriodKeyValue == ti.PeriodKeyValue && r.TableInstanceId == ti.Id
                              && r.RowKeyValue == seg.RowKey && !r.IsDeleted)
                    from per in db.Periods.AsNoTracking()
                    where per.ProjectId == d.ProjectId && per.PeriodKeyValue == ti.PeriodKeyValue
                          && seg.ValidFrom <= per.PeriodEnd
                          && !db.PermitSegments.Any(n =>
                              n.DocumentId == seg.DocumentId && n.HeaderFieldDefId == seg.HeaderFieldDefId
                              && n.TableDefId == seg.TableDefId && n.SheetCopyId == seg.SheetCopyId
                              && n.RowKey == seg.RowKey && n.ColumnDefId == seg.ColumnDefId
                              && n.ValidFrom > seg.ValidFrom && n.ValidFrom <= per.PeriodStart)
                    select new { seg.Id, Period = ti.PeriodKeyValue })
                .Distinct().ToListAsync(ct).ConfigureAwait(false);
            foreach (var id in rowSegmentIds)
            {
                segmentPeriods[id] = [];
            }

            foreach (var x in inForce)
            {
                segmentPeriods[x.Id].Add(x.Period);
            }

            foreach (var month in archivedMonths)
            {
                if (segmentPeriods.TryGetValue(month.SegmentId, out var months) && !months.Contains(month.PeriodKey))
                {
                    months.Add(month.PeriodKey);
                }
            }
        }

        static Dictionary<string, string> Copy(Domain.ValueObjects.LocalizedText text)
            => text.Values.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

        // ⚠ The order of the merge is that in which the database took the lines, or the first ones would not be those of the whole list. So the texts are
        // not compared again: the server has other rules for them. A header field and a cell have their number in the answer; the archived cells
        // follow the live ones, and a month is in one of the two places. The history has the document, the month (0 for a segment), ValidFrom and Id.
        var page = headers
            .Select((x, number) => (Order: (x.DocumentId, 0, 0, 0L, (long)number), Periods: (IReadOnlyList<int>?)null, Column: (int?)null, Item: new PermitUsageItemDto(
                PermitUsageKinds.Header, x.DocumentId, x.DocumentKey, x.ProjectId, x.ProjectCode, null,
                null, null, null, null, null, null, x.FieldCode, Copy(x.FieldLabel))))
            .Concat(cells.Select((x, number) => (Order: (x.DocumentId, 1, x.PeriodKey, 0L, (long)number),
                Periods: (IReadOnlyList<int>?)[x.PeriodKey], Column: (int?)x.ColumnDefId, Item: new PermitUsageItemDto(
                PermitUsageKinds.Cell, x.DocumentId, x.DocumentKey, x.ProjectId, x.ProjectCode, x.PeriodKey,
                x.SheetCode, Copy(x.SheetName), x.TableCode, Copy(x.TableName), x.RowKey, x.RowOrdinal,
                x.FieldCode, Copy(x.FieldLabel)))))
            .Concat(history.Select(x =>
            {
                var table = x.TableDefId is { } tableId ? historyTables[tableId] : null;
                var (fieldCode, fieldLabel) = x.HeaderFieldDefId is { } fieldId
                    ? (historyFields[fieldId].Code, historyFields[fieldId].LabelL10n)
                    : (historyColumns[x.ColumnDefId!.Value].Code, historyColumns[x.ColumnDefId!.Value].HeaderL10n);
                IReadOnlyList<int>? periods = table is null ? null
                    : x.PeriodKey is { } partPeriod ? [partPeriod]
                    : segmentPeriods[x.Id];
                return (Order: (x.DocumentId, 2, x.PeriodKey ?? 0, (long)x.ValidFrom.DayNumber, x.Id),
                    Periods: periods,
                    Column: x.ColumnDefId,
                    Item: new PermitUsageItemDto(
                        PermitUsageKinds.History, x.DocumentId, x.DocumentKey, x.ProjectId, x.ProjectCode, x.PeriodKey,
                        table?.SheetCode, table is null ? null : Copy(table.SheetName), table?.TableCode,
                        table is null ? null : Copy(table.TableName), x.RowKey, null, fieldCode, Copy(fieldLabel), x.ValidFrom));
            }))
            .OrderBy(p => p.Order)
            .Take(take)
            .ToList();
        var items = page.Select(p => p.Item).ToList();

        // A record of the history has the column of one version; a month of the document may be on another.
        var asked = page.Where(p => p.Item.Kind == PermitUsageKinds.History && p.Column != null)
            .SelectMany(p => (p.Periods ?? []).Select(month => (p.Item.DocumentId, PeriodKey: month, ColumnDefId: p.Column!.Value)))
            .Distinct().ToList();
        List<PermitMonthColumn> monthColumns = asked.Count > 0 && PermitHistoryUsage.HasOtherVersions(tables)
            ? await ArchivedEntryUsage.MonthColumnsAsync(db, asked, tables, ct).ConfigureAwait(false)
            : [];

        return new PermitUsagePage(
            counted with { Items = items },
            [.. page.Select(p => p.Periods)],
            [.. page.Select(p => p.Column)],
            [.. monthColumns.OrderBy(m => m.DocumentId).ThenBy(m => m.PeriodKey).ThenBy(m => m.ColumnDefId).ThenBy(m => m.HeldColumnId)]);
    }

    private const string NoKeys = "[]";

    /// <summary>The months and columns of the places, for <see cref="ArchivedEntryUsage.Keys"/>; <c>null</c> - all places. A later permit of a row goes by its id.</summary>
    private static string? KeysOf(IEnumerable<PermitPlace>? places)
        => places is null
            ? null
            : System.Text.Json.JsonSerializer.Serialize(places
                .Where(p => p.SegmentId is null && p.PeriodKey is not null && p.ColumnDefId is not null)
                .Select(p => new ArchivedEntryUsage.PlaceKey(p.DocumentId, p.PeriodKey!.Value, p.ColumnDefId!.Value)).Distinct());

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, int>> CountUsedInDocumentsAsync(
        IReadOnlyCollection<long> permitIds, IReadOnlyCollection<int>? projectIds, CancellationToken ct)
    {
        var permits = permitIds.Distinct().ToList();
        if (permits.Count == 0)
        {
            return new Dictionary<long, int>();
        }

        var projects = projectIds?.ToList();

        var fromHeaders = await HeaderUses(permits, projects)
            .Select(u => new { Permit = u.Owner, u.Document }).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var fromCells = await CellUses(permits, projects)
            .Select(u => new { Permit = u.Owner, u.Document }).Distinct().ToListAsync(ct).ConfigureAwait(false);

        var tables = await PermitHistoryUsage.TablesOfEntriesAsync(db, permits, ct).ConfigureAwait(false);

        var fromHistory = (await HistoryDocumentsAsync(permits, projects, tables, ct).ConfigureAwait(false))
            .Select(u => new { Permit = u.EntryId, Document = u.DocumentId });

        return fromHeaders.Concat(fromCells).Concat(fromHistory)
            .Distinct()
            .GroupBy(x => x.Permit)
            .ToDictionary(g => g.Key, g => g.Count());
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, int>> CountTypeUsedInDocumentsAsync(
        IReadOnlyCollection<int> headerRegistryDefIds, IReadOnlyCollection<int>? projectIds, CancellationToken ct)
    {
        var types = headerRegistryDefIds.Distinct().ToList();
        if (types.Count == 0)
        {
            return new Dictionary<int, int>();
        }

        var projects = projectIds?.ToList();

        var fromHeaders = await HeaderUsesOfTypes(types, projects)
            .Select(u => new { Type = u.TypeOwner, u.Document }).Distinct().ToListAsync(ct).ConfigureAwait(false);

        // The cells without doc.Document, the projects below: joined, the server reads the cells of every document (measured 12 times slower).
        var fromCells = (await CellPlacesOfTypesAsync(types, withPlaces: false, ct).ConfigureAwait(false))
            .Select(u => new { Type = u.TypeOwner, u.Document });

        var typeOf = await TypesOfPermitsAsync(types, ct).ConfigureAwait(false);
        var tables = await PermitHistoryUsage.TablesOfEntriesAsync(db, typeOf.Keys, ct).ConfigureAwait(false);

        // Asked by the permits, not by the type: the type of each is known already.
        var fromHistory = (await HistoryDocumentsAsync(typeOf.Keys, projects: null, tables, ct).ConfigureAwait(false))
            .Select(u => new { Type = typeOf[u.EntryId], Document = u.DocumentId });

        var used = fromCells.Union(fromHistory).ToList();
        if (projects is not null && used.Count > 0)
        {
            // Once, for the cells, the history and the archive together.
            var visible = await InProjectsAsync([.. used.Select(u => u.Document).Distinct()], projects, ct).ConfigureAwait(false);
            used.RemoveAll(u => !visible.Contains(u.Document));
        }

        return fromHeaders.Union(used)
            .GroupBy(x => x.Type)
            .ToDictionary(g => g.Key, g => g.Count());
    }

    /// <summary>How many documents the query and the archive name together; a document of both counts once.</summary>
    private static async Task<int> CountWithAsync(IQueryable<long> live, List<long> archived, CancellationToken ct)
    {
        var count = await live.CountAsync(ct).ConfigureAwait(false);
        return archived.Count == 0
            ? count
            : count + archived.Count - await live.CountAsync(id => EF.Parameter(archived).Contains(id), ct).ConfigureAwait(false);
    }

    /// <summary>The visible documents whose history or archive uses the permits (B56), each pair once.</summary>
    private async Task<List<ArchivedEntryUsage.EntryDocument>> HistoryDocumentsAsync(
        IReadOnlyCollection<long> permits, List<int>? projects, string tables, CancellationToken ct)
    {
        var used = (await PermitHistoryUsage.DocumentsAsync(db, permits, tables, ct).ConfigureAwait(false))
            .Union(await ArchivedEntryUsage.DocumentsAsync(db, permits, tables, ct).ConfigureAwait(false))
            .ToList();
        if (projects is null || used.Count == 0)
        {
            return used;
        }

        var visible = await InProjectsAsync([.. used.Select(u => u.DocumentId).Distinct()], projects, ct).ConfigureAwait(false);
        return used.FindAll(u => visible.Contains(u.DocumentId));
    }

    private Task<HashSet<long>> InProjectsAsync(List<long> documents, List<int> projects, CancellationToken ct)
        => db.Documents.AsNoTracking()
            .Where(d => EF.Parameter(documents).Contains(d.Id) && projects.Contains(d.ProjectId))
            .Select(d => d.Id)
            .ToHashSetAsync(ct);

    private Task<Dictionary<long, int>> TypesOfPermitsAsync(List<int> types, CancellationToken ct)
        => db.RegistryEntries.AsNoTracking()
            .Where(e => !e.IsDeleted && types.Contains(e.RegistryDefId))
            .Select(e => new { e.Id, e.RegistryDefId })
            .ToDictionaryAsync(e => e.Id, e => e.RegistryDefId, ct);

    /// <summary>A permit as the value of a header field or a cell. One question for the numbers and for the places.</summary>
    private sealed class Use
    {
        /// <summary>The permit.</summary>
        public long Owner { get; init; }

        /// <summary>The header registry of its type; only of the questions about types.</summary>
        public int TypeOwner { get; init; }

        public long Document { get; init; }

        /// <summary>Month and column; only of a cell.</summary>
        public int Period { get; init; }

        public int Column { get; init; }
    }

    private IQueryable<Use> HeaderUses(List<long> permits, List<int>? projects)
        => from v in db.DocumentHeaderValues.AsNoTracking()
           where v.ValueRegistryEntryId != null && permits.Contains(v.ValueRegistryEntryId.Value)
           join d in db.Documents.AsNoTracking() on v.DocumentId equals d.Id
           where projects == null || projects.Contains(d.ProjectId)
           select new Use { Owner = v.ValueRegistryEntryId!.Value, Document = d.Id };

    /// <summary>The cells with the permits, in documents of all projects.</summary>
    /// <remarks>
    /// Without <c>doc.Document</c>: the server may start from that small table and look for the cells of each document, as <c>RegistryStore</c> has seen (8.7 s
    /// for one entry). From the cells of the permits every other table is one search by its key. The caller leaves out the documents not to be seen.
    /// </remarks>
    private IQueryable<Use> CellPlaces(List<long> permits)
        => from c in db.CellValues.AsNoTracking()
           where c.ValueRegistryEntryId != null && permits.Contains(c.ValueRegistryEntryId.Value)
           join r in SoughtRows.ById(db)
               on new { c.PeriodKeyValue, Id = c.TableRowId } equals new { r.PeriodKeyValue, r.Id }
           where !r.IsDeleted
           join ti in SoughtRows.TablesById(db)
               on new { r.PeriodKeyValue, Id = r.TableInstanceId } equals new { ti.PeriodKeyValue, ti.Id }
           select new Use { Owner = c.ValueRegistryEntryId!.Value, Document = ti.DocumentId, Period = c.PeriodKeyValue, Column = c.ColumnDefId };

    /// <summary>As <see cref="CellPlaces"/>, in documents of the projects.</summary>
    /// <remarks>
    /// For the numbers of single permits the join is the faster form (0 against 62 ms, measured with 5 documents and at most 5 cells of a
    /// permit); for all permits of a type it is not (<see cref="CountTypeUsedInDocumentsAsync"/>).
    /// </remarks>
    private IQueryable<Use> CellUses(List<long> permits, List<int>? projects)
        => from c in db.CellValues.AsNoTracking()
           where c.ValueRegistryEntryId != null && permits.Contains(c.ValueRegistryEntryId.Value)
           join r in SoughtRows.ById(db)
               on new { c.PeriodKeyValue, Id = c.TableRowId } equals new { r.PeriodKeyValue, r.Id }
           where !r.IsDeleted
           join ti in SoughtRows.TablesById(db)
               on new { r.PeriodKeyValue, Id = r.TableInstanceId } equals new { ti.PeriodKeyValue, ti.Id }
           join d in db.Documents.AsNoTracking() on ti.DocumentId equals d.Id
           where projects == null || projects.Contains(d.ProjectId)
           select new Use { Owner = c.ValueRegistryEntryId!.Value, Document = d.Id, Period = c.PeriodKeyValue, Column = c.ColumnDefId };

    /// <summary>As <see cref="HeaderUses"/>, by the types of the permits.</summary>
    private IQueryable<Use> HeaderUsesOfTypes(List<int> types, List<int>? projects)
        => from v in db.DocumentHeaderValues.AsNoTracking()
           where v.ValueRegistryEntryId != null
           join e in db.RegistryEntries.AsNoTracking() on v.ValueRegistryEntryId equals e.Id
           where !e.IsDeleted && types.Contains(e.RegistryDefId)
           join d in db.Documents.AsNoTracking() on v.DocumentId equals d.Id
           where projects == null || projects.Contains(d.ProjectId)
           select new Use { TypeOwner = e.RegistryDefId, Document = d.Id };

    /// <summary>The cells with permits of the types, in documents of all projects: each document of a type once, or each month and column of it.</summary>
    /// <remarks>
    /// ⛔ One command, but the cells are put aside first, and their number says how their rows are read; the server cannot be asked to choose, as it may take
    /// <c>doc.TableRow</c> for a small table. Few cells: each row is sought by its key, whatever the month holds. Left to the server, 50 cells beside 200 000 rows
    /// were a million pages, and with the order of the joins kept still a reading of the whole month. Many cells: the server may read the month once, as a search
    /// for each of 100 000 was 307 000 pages instead of 2 000. The permits of the types are put aside too, for the server to know how many there are.
    /// </remarks>
    private Task<List<Use>> CellPlacesOfTypesAsync(List<int> types, bool withPlaces, CancellationToken ct)
    {
        FormattableString sql = $"""
            SET NOCOUNT ON;
            SELECT e.Id, e.RegistryDefId INTO #permits
              FROM OPENJSON({System.Text.Json.JsonSerializer.Serialize(types)}) WITH (Id int '$') AS t
              JOIN dic.RegistryEntry AS e ON e.RegistryDefId = t.Id AND e.IsDeleted = 0;
            SELECT e.RegistryDefId, c.PeriodKey, c.TableRowId, c.ColumnDefId INTO #cells
              FROM #permits AS e
              JOIN doc.CellValue AS c ON c.ValueRegistryEntryId = e.Id AND c.ValueRegistryEntryId IS NOT NULL;
            IF @@ROWCOUNT <= {CellsSoughtOneByOne}
                SELECT DISTINCT CAST(0 AS bigint) AS Owner, c.RegistryDefId AS TypeOwner, i.DocumentId AS Document,
                       CASE WHEN {withPlaces} = 1 THEN c.PeriodKey ELSE 0 END AS Period, CASE WHEN {withPlaces} = 1 THEN c.ColumnDefId ELSE 0 END AS [Column]
                  FROM #cells AS c
                  JOIN doc.TableRow AS r WITH (FORCESEEK (PK_TableRow (PeriodKey, Id))) ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId AND r.IsDeleted = 0
                  JOIN doc.TableInstance AS i WITH (FORCESEEK (PK_TableInstance (PeriodKey, Id))) ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId;
            ELSE
                SELECT DISTINCT CAST(0 AS bigint) AS Owner, c.RegistryDefId AS TypeOwner, i.DocumentId AS Document,
                       CASE WHEN {withPlaces} = 1 THEN c.PeriodKey ELSE 0 END AS Period, CASE WHEN {withPlaces} = 1 THEN c.ColumnDefId ELSE 0 END AS [Column]
                  FROM #cells AS c
                  JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId AND r.IsDeleted = 0
                  JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                OPTION (FORCE ORDER);
            """;
        return db.Database.SqlQuery<Use>(sql).ToListAsync(ct);
    }

    /// <summary>Up to so many cells of the types their rows are sought one by one: about 0.1 s of processor.</summary>
    private const int CellsSoughtOneByOne = 10_000;

    /// <inheritdoc />
    public async Task<PermitPlaces> FindPlacesAsync(
        IReadOnlyCollection<long> permitIds, IReadOnlyCollection<int>? projectIds, CancellationToken ct)
    {
        var permits = permitIds.Distinct().ToList();
        if (permits.Count == 0)
        {
            return PermitPlaces.None;
        }

        var projects = projectIds?.ToList();
        var headers = await HeaderUses(permits, projects)
            .Select(u => new { u.Owner, u.Document }).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var cells = await CellPlaces(permits)
            .Select(u => new { u.Owner, u.Document, u.Period, u.Column }).Distinct().ToListAsync(ct).ConfigureAwait(false);
        return await WithHistoryAsync(
            [
                .. headers.Select(u => new PermitPlace(u.Owner, u.Document, null, null)),
                .. cells.Select(u => new PermitPlace(u.Owner, u.Document, u.Period, u.Column)),
            ],
            permits, permit => permit, projects, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<PermitPlaces> FindTypePlacesAsync(
        IReadOnlyCollection<int> headerRegistryDefIds, IReadOnlyCollection<int>? projectIds, CancellationToken ct)
    {
        var types = headerRegistryDefIds.Distinct().ToList();
        if (types.Count == 0)
        {
            return PermitPlaces.None;
        }

        var projects = projectIds?.ToList();
        var headers = await HeaderUsesOfTypes(types, projects)
            .Select(u => new { u.TypeOwner, u.Document }).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var cells = await CellPlacesOfTypesAsync(types, withPlaces: true, ct).ConfigureAwait(false);
        var typeOf = await TypesOfPermitsAsync(types, ct).ConfigureAwait(false);
        return await WithHistoryAsync(
            [
                .. headers.Select(u => new PermitPlace(u.TypeOwner, u.Document, null, null)),
                .. cells.Select(u => new PermitPlace(u.TypeOwner, u.Document, u.Period, u.Column)),
            ],
            typeOf.Keys, permit => typeOf[permit], projects, ct).ConfigureAwait(false);
    }

    /// <summary>The places of the values together with those of the history and the archive, and what is needed to ask who sees them.</summary>
    /// <param name="values">Places of the values; those of the cells in all projects.</param>
    /// <param name="permits">Permits.</param>
    /// <param name="owner">What a permit counts for.</param>
    /// <param name="projects">Projects, or all.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<PermitPlaces> WithHistoryAsync(
        List<PermitPlace> values, IReadOnlyCollection<long> permits, Func<long, long> owner, List<int>? projects, CancellationToken ct)
    {
        var tables = await PermitHistoryUsage.TablesOfEntriesAsync(db, permits, ct).ConfigureAwait(false);
        var history = (await PermitHistoryUsage.PlacesAsync(db, permits, tables, ct).ConfigureAwait(false))
            .Union(await ArchivedEntryUsage.PlacesOfEntriesAsync(db, permits, tables, ct).ConfigureAwait(false))
            .ToList();
        var places = values.Union(history.Select(u => new PermitPlace(owner(u.EntryId), u.DocumentId, u.PeriodKey, u.ColumnDefId))).ToList();
        if (projects is not null && places.Count > 0)
        {
            // Once, for the cells, the history and the archive together.
            var visible = await InProjectsAsync([.. places.Select(p => p.DocumentId).Distinct()], projects, ct).ConfigureAwait(false);
            places.RemoveAll(p => !visible.Contains(p.DocumentId));
            history.RemoveAll(u => !visible.Contains(u.DocumentId));
        }

        return await WithColumnsAsync(places, history.Select(u => (u.DocumentId, u.PeriodKey, u.ColumnDefId)), tables, ct).ConfigureAwait(false);
    }

    /// <summary>The live parts of a month of one permit, by month and column, and its later permits of rows in every month, live or archived; in all projects.</summary>
    private async Task<List<PermitPlace>> RowHistoryPlacesAsync(
        long permitId, int? periodKey, string tables, List<ArchivedEntryUsage.SegmentMonth> archivedMonths, CancellationToken ct)
    {
        var live = await PermitHistoryUsage.RowRecordsAsync(db, [permitId], tables, ct).ConfigureAwait(false);
        return live.Where(u => periodKey == null || u.PeriodKey == periodKey)
            .GroupBy(u => (u.DocumentId, u.PeriodKey, u.ColumnDefId, u.SegmentId))
            .Select(g => new PermitPlace(permitId, g.Key.DocumentId, g.Key.PeriodKey, g.Key.ColumnDefId, IsHistory: true, g.Count(), g.Key.SegmentId))
            .Union(archivedMonths.Select(
                m => new PermitPlace(permitId, m.DocumentId, m.PeriodKey, m.ColumnDefId, IsHistory: true, SegmentId: m.SegmentId)))
            .ToList();
    }

    /// <summary>Takes out the places in documents of other projects: one question for the cells, the history and the archive together.</summary>
    private async Task LeaveProjectsAsync(List<PermitPlace> places, List<int>? projects, CancellationToken ct)
    {
        if (projects is not null && places.Count > 0)
        {
            var visible = await InProjectsAsync([.. places.Select(p => p.DocumentId).Distinct()], projects, ct).ConfigureAwait(false);
            places.RemoveAll(p => !visible.Contains(p.DocumentId));
        }
    }

    /// <summary>The places with what is needed to ask who sees them.</summary>
    /// <param name="places">All places.</param>
    /// <param name="history">Document, month and column of those of the history and of the archive.</param>
    /// <param name="tables">The pairs of <see cref="PermitHistoryUsage.TablesOfEntriesAsync"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<PermitPlaces> WithColumnsAsync(
        List<PermitPlace> places, IEnumerable<(long DocumentId, int? PeriodKey, int? ColumnDefId)> history, string tables, CancellationToken ct)
    {
        var columnIds = places.Select(p => p.ColumnDefId).OfType<int>().Distinct().ToList();
        var columns = await (
                from column in db.ColumnDefs.AsNoTracking()
                where EF.Parameter(columnIds).Contains(column.Id)
                join table in db.TableDefs.AsNoTracking() on column.TableDefId equals table.Id
                select new { column.Id, TableCode = table.Code, column.Code })
            .ToDictionaryAsync(c => c.Id, c => new PermitPlaceColumn(c.TableCode, c.Code), ct).ConfigureAwait(false);

        // As on the page of a permit: a record of the history has the column of one version; a month of the document may be on another.
        var asked = history.Where(u => u.PeriodKey is not null && u.ColumnDefId is not null)
            .Select(u => (u.DocumentId, PeriodKey: u.PeriodKey!.Value, ColumnDefId: u.ColumnDefId!.Value)).Distinct().ToList();
        List<PermitMonthColumn> monthColumns = asked.Count > 0 && PermitHistoryUsage.HasOtherVersions(tables)
            ? await ArchivedEntryUsage.MonthColumnsAsync(db, asked, tables, ct).ConfigureAwait(false)
            : [];
        return new PermitPlaces(places, columns, monthColumns);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Власник - транзакція (<c>@LockOwner = 'Transaction'</c>): замок знімає коміт чи відкат, забути
    /// <c>sp_releaseapplock</c> неможливо; поза транзакцією <c>sp_getapplock</c> відмовляє - викликач мусить її відкрити.
    /// Ім'я ресурсу - хеш (тип + номер): ресурс applock не довший за 255 символів, а номер сам до 200.
    /// </remarks>
    public async Task LockNumberAsync(string typeCode, string number, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(typeCode);
        ArgumentException.ThrowIfNullOrEmpty(number);

        var key = string.Create(
            System.Globalization.CultureInfo.InvariantCulture, $"{typeCode.ToUpperInvariant()}\n{number.ToUpperInvariant()}");
        var resource = "ecr.permit-number." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));

        var result = new Microsoft.Data.SqlClient.SqlParameter("@rc", System.Data.SqlDbType.Int)
        {
            Direction = System.Data.ParameterDirection.Output,
        };

        await db.Database.ExecuteSqlRawAsync(
            "EXEC @rc = sp_getapplock @Resource = @res, @LockMode = N'Exclusive', "
            + "@LockOwner = N'Transaction', @LockTimeout = @timeout;",
            [
                result,
                new Microsoft.Data.SqlClient.SqlParameter("@res", resource),
                new Microsoft.Data.SqlClient.SqlParameter("@timeout", NumberLockTimeoutMs),
            ],
            ct).ConfigureAwait(false);

        // ⚠ Не дочекалися (-1, -2, -3) - та сама відмова 409, що й на вичерпаному очікуванні блокування: нічого не збережено,
        // дію можна повторити. Це НЕ «дубль»: хто тримає замок, ще міг не закомітити.
        if (result.Value is not int rc || rc < 0)
        {
            throw new Application.Errors.ConcurrencyConflictException(
                Domain.Errors.ErrorCodes.SheetBusy,
                "Дозволи з цим номером саме створюються чи змінюються. Нічого не збережено; повторіть дію за мить.",
                new Dictionary<string, object?> { ["messageKey"] = LockWaitGuard.MessageKey });
        }
    }
}
