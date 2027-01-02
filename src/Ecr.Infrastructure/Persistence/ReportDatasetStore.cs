using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Flert;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Сховище описів звітних наборів (<c>cfg.ReportDataset*</c>).</summary>
/// <remarks>
/// Чернетка зберігається ЦІЛКОМ: дочірні рядки редакції видаляються й пишуться заново в одній транзакції. Опис малий
/// (до 250 колонок × 12 джерел), а порівняння «що змінилось» дало б більше коду й помилок, ніж заощадило б запису.
/// Гонки (дві чернетки, дві публікації) закриває база: унікальні фільтровані індекси й відмітка <c>RowVersion</c>.
/// </remarks>
public sealed class ReportDatasetStore(EcrDbContext db) : IReportDatasetStore
{
    private const int UniqueIndexViolation = 2601;
    private const int UniqueConstraintViolation = 2627;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportDatasetListItem>> ListAsync(string? templateCode, bool includeArchived, CancellationToken ct)
    {
        var datasets = await db.ReportDatasets.AsNoTracking().Where(d => includeArchived || d.IsActive)
            .OrderBy(d => d.Code).ToListAsync(ct).ConfigureAwait(false);
        var revisions = await db.ReportDatasetRevisions.AsNoTracking()
            .Where(r => r.Status != ReportDatasetRevisionStatus.Superseded)
            .ToListAsync(ct).ConfigureAwait(false);
        var revisionIds = revisions.Select(r => r.Id).ToList();
        var templates = await db.ReportDatasetSources.AsNoTracking()
            .Where(s => revisionIds.Contains(s.RevisionId))
            .Select(s => new { s.RevisionId, s.TemplateCode })
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        var rebuilds = await ViewRebuildsAsync(ct).ConfigureAwait(false);

        var result = new List<ReportDatasetListItem>(datasets.Count);
        foreach (var d in datasets)
        {
            var published = revisions.FirstOrDefault(r => r.DatasetId == d.Id && r.Status == ReportDatasetRevisionStatus.Published);
            var draft = revisions.FirstOrDefault(r => r.DatasetId == d.Id && r.Status == ReportDatasetRevisionStatus.Draft);
            var shown = published ?? draft;
            var codes = shown is null
                ? []
                : templates.Where(t => t.RevisionId == shown.Id).Select(t => t.TemplateCode)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            if (templateCode is not null && !codes.Contains(templateCode, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var (since, failedAt) = ReportViewRebuild.Of(rebuilds, d.IsActive ? codes : []);
            result.Add(new ReportDatasetListItem(
                d.Id, d.Code, d.NameL10n.Values, d.Consumer, d.IsActive, published?.Revision, published?.PublishedAt, draft is not null, codes)
            {
                ViewsRebuildingSince = since,
                ViewsRebuildFailedAt = failedAt,
            });
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportViewRebuild>> ViewRebuildsAsync(CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQuery<ReportViewRebuild>($"SELECT TemplateCode, RebuildingSince, FailedAt FROM rpt.fn_ReportViewRebuilds()")
            .ToListAsync(ct).ConfigureAwait(false);
        return
        [
            .. rows.Select(r => new ReportViewRebuild(
                r.TemplateCode,
                r.RebuildingSince is { } since ? DateTime.SpecifyKind(since, DateTimeKind.Utc) : null,
                r.FailedAt is { } failedAt ? DateTime.SpecifyKind(failedAt, DateTimeKind.Utc) : null)),
        ];
    }

    /// <inheritdoc />
    public async Task<bool?> IsArchivedAsync(int datasetId, CancellationToken ct)
        => await db.ReportDatasets.AsNoTracking().Where(d => d.Id == datasetId).Select(d => (bool?)!d.IsActive)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool?> WasPublishedAsync(int datasetId, CancellationToken ct)
        => await ExistsAsync(datasetId, ct).ConfigureAwait(false)
            ? await db.ReportDatasetRevisions.AsNoTracking().AnyAsync(r => r.DatasetId == datasetId && r.Status != ReportDatasetRevisionStatus.Draft, ct).ConfigureAwait(false)
            : null;

    /// <inheritdoc />
    public Task<bool> DeleteNeverPublishedAsync(int datasetId, CancellationToken ct)
        => RetriableAsync(() => DeleteNeverPublishedCoreAsync(datasetId, ct));

    private async Task<bool> DeleteNeverPublishedCoreAsync(int datasetId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            // Порядок — за зовнішніми ключами: мапінг посилається на колонки й джерела, ті — на редакцію. Тригери незмінності
            // пропускають лише чернетку (Status = 0): якщо набір тим часом опублікували, видалення стане на 50433 → відкат.
            var drafts = db.ReportDatasetRevisions.Where(r => r.DatasetId == datasetId && r.Status == ReportDatasetRevisionStatus.Draft);
            await db.ReportDatasetMaps.Where(m => drafts.Any(r => r.Id == m.RevisionId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.ReportDatasetColumns.Where(c => drafts.Any(r => r.Id == c.RevisionId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.ReportDatasetSources.Where(s => drafts.Any(r => r.Id == s.RevisionId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await drafts.ExecuteDeleteAsync(ct).ConfigureAwait(false);

            if (await db.ReportDatasetRevisions.AnyAsync(r => r.DatasetId == datasetId, ct).ConfigureAwait(false))
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                return false;
            }

            var deleted = await db.ReportDatasets.Where(d => d.Id == datasetId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return deleted > 0;
        }
        catch (DbUpdateException)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            return false;
        }
        catch (SqlException ex) when (ex.Number == RevisionFrozenError)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return false;
        }
    }

    /// <summary>Тригер незмінності опублікованої редакції (<c>17-rpt-datasets.sql</c>).</summary>
    private const int RevisionFrozenError = 50433;

    /// <inheritdoc />
    public async Task<int?> FindIdByCodeAsync(string code, CancellationToken ct)
        => await db.ReportDatasets.AsNoTracking().Where(d => d.Code == code).Select(d => (int?)d.Id)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<ReportDatasetRevisionSpec?> GetDraftAsync(int datasetId, CancellationToken ct)
        => GetAsync(datasetId, ReportDatasetRevisionStatus.Draft, ct);

    /// <inheritdoc />
    public Task<ReportDatasetRevisionSpec?> GetPublishedAsync(int datasetId, CancellationToken ct)
        => GetAsync(datasetId, ReportDatasetRevisionStatus.Published, ct);

    /// <inheritdoc />
    public Task<bool> ExistsAsync(int datasetId, CancellationToken ct)
        => db.ReportDatasets.AsNoTracking().AnyAsync(d => d.Id == datasetId, ct);

    /// <inheritdoc />
    public Task<int?> CreateAsync(ReportDatasetSpec spec, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return RetriableAsync(() => CreateCoreAsync(spec, utcNow, ct));
    }

    /// <summary>
    /// Транзакція запису — лише всередині стратегії виконання: стратегія повторів API (тимчасові збої SQL) не дозволяє
    /// транзакцію, відкриту поза нею (знайдено API-тестом: створення набору давало 500). Повтор починається з чистого
    /// відстеження — сутності невдалої спроби не мають піти в базу вдруге.
    /// </summary>
    private Task<T> RetriableAsync<T>(Func<Task<T>> body)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            return body();
        }

        var attempt = 0;
        return db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (attempt++ > 0)
            {
                db.ChangeTracker.Clear();
            }

            return await body().ConfigureAwait(false);
        });
    }

    private async Task<int?> CreateCoreAsync(ReportDatasetSpec spec, DateTime utcNow, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            var dataset = new ReportDataset(spec.Code, new LocalizedText(spec.Name));
            dataset.Describe(new LocalizedText(spec.Name), spec.Description is null ? null : new LocalizedText(spec.Description), spec.Consumer);
            db.ReportDatasets.Add(dataset);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            var revision = new ReportDatasetRevision(dataset.Id, 1);
            revision.TouchDraft(utcNow);
            db.ReportDatasetRevisions.Add(revision);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            AddChildren(revision.Id, spec);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return dataset.Id;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            return null;
        }
    }

    /// <inheritdoc />
    public Task<byte[]?> SaveDraftAsync(
        int datasetId, ReportDatasetSpec spec, byte[]? rowVersion, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return RetriableAsync(() => SaveDraftCoreAsync(datasetId, spec, rowVersion, utcNow, ct));
    }

    private async Task<byte[]?> SaveDraftCoreAsync(
        int datasetId, ReportDatasetSpec spec, byte[]? rowVersion, DateTime utcNow, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            var dataset = await db.ReportDatasets.FirstOrDefaultAsync(d => d.Id == datasetId, ct).ConfigureAwait(false);
            if (dataset is null)
            {
                return null;
            }

            var draft = await db.ReportDatasetRevisions
                .FirstOrDefaultAsync(r => r.DatasetId == datasetId && r.Status == ReportDatasetRevisionStatus.Draft, ct).ConfigureAwait(false);

            if (rowVersion is null)
            {
                if (draft is not null)
                {
                    return null; // чернетку тим часом створив хтось інший
                }

                var last = await db.ReportDatasetRevisions.Where(r => r.DatasetId == datasetId)
                    .MaxAsync(r => (int?)r.Revision, ct).ConfigureAwait(false) ?? 0;
                draft = new ReportDatasetRevision(datasetId, last + 1);
                draft.TouchDraft(utcNow);
                db.ReportDatasetRevisions.Add(draft);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            else
            {
                if (draft is null)
                {
                    return null;
                }

                // ⛔ Позначка версії звіряється В БАЗІ й ПЕРШОЮ дією транзакції. Звірка прочитаного рядка в памʼяті гонки не
                // ловить: двоє читають ту саму версію, і другий перезаписує опис першого. Не ловить її й оновлення самого
                // рядка редакції наприкінці — якщо час збереження збігся, EF змін не бачить і UPDATE не шле (знайдено
                // тестом гонки). Тут оновлення безумовне: переможець бере блокування рядка, другий чекає й отримує 0 рядків.
                var draftId = draft.Id;
                var touched = await db.ReportDatasetRevisions
                    .Where(r => r.Id == draftId && r.Status == ReportDatasetRevisionStatus.Draft && r.RowVersion == rowVersion)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.DraftSavedAt, utcNow), ct).ConfigureAwait(false);
                if (touched == 0)
                {
                    return null;
                }

                await db.Entry(draft).ReloadAsync(ct).ConfigureAwait(false);

                // Порядок видалення — за зовнішніми ключами: мапінг посилається на колонки й джерела.
                await db.ReportDatasetMaps.Where(m => m.RevisionId == draft.Id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await db.ReportDatasetColumns.Where(c => c.RevisionId == draft.Id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await db.ReportDatasetSources.Where(s => s.RevisionId == draft.Id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            }

            dataset.Describe(new LocalizedText(spec.Name), spec.Description is null ? null : new LocalizedText(spec.Description), spec.Consumer);
            AddChildren(draft.Id, spec);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return draft.RowVersion;
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            return null;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            return null;
        }
    }

    /// <inheritdoc />
    public Task<ReportDatasetRevisionInfo?> PublishDraftAsync(
        int datasetId, byte[] rowVersion, int userId, string reason, DateTime utcNow, CancellationToken ct)
        => RetriableAsync(() => PublishDraftCoreAsync(datasetId, rowVersion, userId, reason, utcNow, ct));

    private async Task<ReportDatasetRevisionInfo?> PublishDraftCoreAsync(
        int datasetId, byte[] rowVersion, int userId, string reason, DateTime utcNow, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            var draft = await db.ReportDatasetRevisions
                .FirstOrDefaultAsync(r => r.DatasetId == datasetId && r.Status == ReportDatasetRevisionStatus.Draft, ct).ConfigureAwait(false);
            if (draft is null || !draft.RowVersion.AsSpan().SequenceEqual(rowVersion))
            {
                return null;
            }

            if (await ReadsShadowAsync(draft.Id, ct).ConfigureAwait(false))
            {
                return null;
            }

            // ⛔ Спершу попередню — заміненою, окремим записом: діюча редакція одна (унікальний фільтрований індекс), і
            // два оновлення в одному SaveChanges могли б піти в порядку «нова діюча раніше, ніж стара замінена».
            var previous = await db.ReportDatasetRevisions
                .FirstOrDefaultAsync(r => r.DatasetId == datasetId && r.Status == ReportDatasetRevisionStatus.Published, ct).ConfigureAwait(false);
            if (previous is not null)
            {
                previous.Supersede();
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            draft.Publish(userId, reason, utcNow);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new ReportDatasetRevisionInfo(draft.Id, draft.Revision, draft.Status, draft.PublishedAt, draft.PublishedByUserId, draft.PublishReason);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            return null;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            return null;
        }
    }

    /// <summary>
    /// Whether a stream of the revision has become a shadow since the check of the request. The calculations are locked first and in the order
    /// of their id, as the mark "Shadow of" does (<see cref="CalcSubjectStreamAdminStore"/>): whichever of the two comes second sees the other.
    /// </summary>
    private async Task<bool> ReadsShadowAsync(int revisionId, CancellationToken ct)
        => await db.Database
            .SqlQuery<int>($"""
                SELECT COUNT(s.ShadowOfId) AS Value
                  FROM (SELECT DISTINCT TOP (1000) c.Id
                          FROM cfg.ReportDatasetSource AS r
                          JOIN calc.CalcSubject AS c ON c.Code = r.CalcSubjectCode
                         WHERE r.RevisionId = {revisionId}
                         ORDER BY c.Id) AS wanted
                 INNER LOOP JOIN calc.CalcSubject AS s WITH (UPDLOCK, HOLDLOCK, FORCESEEK) ON s.Id = wanted.Id
                """)
            .SingleAsync(ct).ConfigureAwait(false) > 0;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportDatasetRevisionInfo>> ListRevisionsAsync(int datasetId, CancellationToken ct)
        => await db.ReportDatasetRevisions.AsNoTracking()
            .Where(r => r.DatasetId == datasetId)
            .OrderByDescending(r => r.Revision)
            .Select(r => new ReportDatasetRevisionInfo(r.Id, r.Revision, r.Status, r.PublishedAt, r.PublishedByUserId, r.PublishReason))
            .ToListAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<DatasetColumnRename>> ColumnRenamesAsync(
        string templateCode, string sheetCode, string tableCode, CancellationToken ct)
    {
        // Колонка «після» належить таблиці з цим кодом у будь-якій версії шаблону; колонка «до» — її попередниця.
        var pairs = await (
            from rename in db.ColumnRenames.AsNoTracking()
            join before in db.ColumnDefs.AsNoTracking() on rename.FromColumnDefId equals before.Id
            join after in db.ColumnDefs.AsNoTracking() on rename.ToColumnDefId equals after.Id
            join table in db.TableDefs.AsNoTracking() on after.TableDefId equals table.Id
            join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
            join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
            join template in db.Templates.AsNoTracking() on version.TemplateId equals template.Id
            where template.Code == templateCode && sheet.Code == sheetCode && table.Code == tableCode && before.Code != after.Code
            select new { From = before.Code, To = after.Code }).Distinct().OrderBy(p => p.From).ThenBy(p => p.To).ToListAsync(ct).ConfigureAwait(false);

        return pairs.Select(p => new DatasetColumnRename(p.From, p.To)).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportDatasetRevisionSpec>> PublishedSpecsAsync(int? datasetId, CancellationToken ct)
    {
        var ids = await (
            from dataset in db.ReportDatasets.AsNoTracking()
            join revision in db.ReportDatasetRevisions.AsNoTracking() on dataset.Id equals revision.DatasetId
            where dataset.IsActive && revision.Status == ReportDatasetRevisionStatus.Published && (datasetId == null || dataset.Id == datasetId)
            orderby dataset.Id
            select dataset.Id).ToListAsync(ct).ConfigureAwait(false);

        var result = new List<ReportDatasetRevisionSpec>(ids.Count);
        foreach (var id in ids)
        {
            if (await GetAsync(id, ReportDatasetRevisionStatus.Published, ct).ConfigureAwait(false) is { } spec)
            {
                result.Add(spec);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TemplateTableHistory>> TableHistoriesAsync(
        IReadOnlyList<DatasetTableKey> tables, int? candidateVersionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tables);
        if (tables.Count == 0)
        {
            return [];
        }

        var templateCodes = tables.Select(t => t.TemplateCode).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var sheetCodes = tables.Select(t => t.SheetCode).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var tableCodes = tables.Select(t => t.TableCode).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var versions = await (
            from version in db.TemplateVersions.AsNoTracking()
            join template in db.Templates.AsNoTracking() on version.TemplateId equals template.Id
            where templateCodes.Contains(template.Code) && (version.Status != TemplateVersionStatus.Draft || version.Id == candidateVersionId)
            orderby version.Id
            select new { version.Id, TemplateCode = template.Code, version.Version, version.PublishedAt })
            .ToListAsync(ct).ConfigureAwait(false);
        var versionIds = versions.Select(v => v.Id).ToList();

        var tableRows = await IdPortions.ReadAsync(
            versionIds,
            portion =>
                from table in db.TableDefs.AsNoTracking()
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                where portion.Contains(sheet.TemplateVersionId) && sheetCodes.Contains(sheet.Code) && tableCodes.Contains(table.Code)
                    && !sheet.IsDeleted && !table.IsDeleted
                orderby table.Id
                select new { TableId = table.Id, sheet.TemplateVersionId, SheetCode = sheet.Code, TableCode = table.Code },
            ct).ConfigureAwait(false);
        var tableIds = tableRows.Select(t => t.TableId).ToList();

        var columnRows = await IdPortions.ReadAsync(
            tableIds,
            portion => db.ColumnDefs.AsNoTracking()
                .Where(c => portion.Contains(c.TableDefId) && !c.IsDeleted)
                .OrderBy(c => c.TableDefId).ThenBy(c => c.Ordinal)
                .Select(c => new { c.Id, c.TableDefId, c.Code, c.DataType, Month = c.IsMonthColumn ? c.MonthNumber : null }),
            ct).ConfigureAwait(false);
        // The names of the month columns of each table over all its versions (rpt.fn_MonthNames), one command for all tables.
        var months = columnRows.Where(c => c.Month is not null).Select(c => c.TableDefId).ToHashSet();
        var versionsOfTable = tableRows
            .GroupBy(t => (Template: versions.First(v => v.Id == t.TemplateVersionId).TemplateCode.ToUpperInvariant(),
                Sheet: t.SheetCode.ToUpperInvariant(), Table: t.TableCode.ToUpperInvariant()))
            .Select(g => g.Select(t => t.TableId).ToList())
            .Where(ids => ids.Exists(months.Contains))
            .Select((ids, key) => new { Key = key, Ids = ids })
            .ToList();
        var names = new Dictionary<(int TableId, string Code), IReadOnlyList<string>>();
        if (versionsOfTable.Count > 0)
        {
            var json = JsonSerializer.Serialize(versionsOfTable);
            var named = await db.Database.SqlQuery<MonthNameRow>(
                    $"SELECT t.[Key] AS TableKey, n.Code, n.Name FROM OPENJSON({json}) WITH ([Key] int '$.Key', Ids nvarchar(max) '$.Ids' AS JSON) AS t CROSS APPLY rpt.fn_MonthNames(t.Ids) AS n")
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var column in named.GroupBy(n => (n.TableKey, Code: n.Code.ToUpperInvariant())))
            {
                List<string> given = [.. column.Select(n => n.Name)];
                foreach (var id in versionsOfTable[column.Key.TableKey].Ids)
                {
                    names[(id, column.Key.Code)] = given;
                }
            }
        }

        var columnsByTable = columnRows.ToLookup(
            c => c.TableDefId,
            c => new TemplateTableColumn(c.Code, c.DataType, c.Month, c.Month is null ? null : names.GetValueOrDefault((c.TableDefId, c.Code.ToUpperInvariant()))));

        var result = new List<TemplateTableHistory>(tables.Count);
        foreach (var key in tables)
        {
            // Кандидат — останній у своєму шаблоні; решта — за часом публікації.
            var history = versions
                .Where(v => string.Equals(v.TemplateCode, key.TemplateCode, StringComparison.OrdinalIgnoreCase))
                .OrderBy(v => v.Id == candidateVersionId ? 1 : 0).ThenBy(v => v.PublishedAt ?? DateTime.MaxValue).ThenBy(v => v.Id)
                .Select(v =>
                {
                    var table = tableRows.FirstOrDefault(t => t.TemplateVersionId == v.Id
                        && string.Equals(t.SheetCode, key.SheetCode, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(t.TableCode, key.TableCode, StringComparison.OrdinalIgnoreCase));
                    return new TemplateTableVersion(
                        v.Id, v.Version, v.Id == candidateVersionId, table is not null, table is null ? [] : [.. columnsByTable[table.TableId]]);
                })
                .ToList();
            var renames = await ColumnRenamesAsync(key.TemplateCode, key.SheetCode, key.TableCode, ct).ConfigureAwait(false);
            result.Add(new TemplateTableHistory(key, history, renames));
        }

        return result;
    }

    private async Task<ReportDatasetRevisionSpec?> GetAsync(int datasetId, ReportDatasetRevisionStatus status, CancellationToken ct)
    {
        var dataset = await db.ReportDatasets.AsNoTracking().FirstOrDefaultAsync(d => d.Id == datasetId, ct).ConfigureAwait(false);
        if (dataset is null)
        {
            return null;
        }

        var revision = await db.ReportDatasetRevisions.AsNoTracking()
            .FirstOrDefaultAsync(r => r.DatasetId == datasetId && r.Status == status, ct).ConfigureAwait(false);
        if (revision is null)
        {
            return null;
        }

        var columns = await db.ReportDatasetColumns.AsNoTracking().Where(c => c.RevisionId == revision.Id)
            .OrderBy(c => c.Ordinal).ToListAsync(ct).ConfigureAwait(false);
        var sources = await db.ReportDatasetSources.AsNoTracking().Where(s => s.RevisionId == revision.Id)
            .OrderBy(s => s.Ordinal).ToListAsync(ct).ConfigureAwait(false);
        var maps = await db.ReportDatasetMaps.AsNoTracking().Where(m => m.RevisionId == revision.Id)
            .Select(m => new { m.SourceId, m.ColumnId, m.Kind, m.ArgsJson }).ToListAsync(ct).ConfigureAwait(false);

        var columnCode = columns.ToDictionary(c => c.Id, c => c.Code);
        var spec = new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema,
            dataset.Code,
            dataset.NameL10n.Values,
            dataset.DescriptionL10n?.Values,
            dataset.Consumer,
            [.. columns.Select(c => new DatasetColumnSpec(c.Code, c.Kind, c.NameL10n?.Values, c.Note))],
            [.. sources.Select(s => new DatasetSourceSpec(
                s.Label,
                s.TemplateCode,
                s.SheetCode,
                s.TableCode,
                s.Shape,
                s.FromYearMonth,
                s.ToYearMonth,
                s.TemplateVersionsJson is null ? null : JsonSerializer.Deserialize<List<string>>(s.TemplateVersionsJson),
                s.SucceedsSourceOrdinal,
                s.RowFilterJson is null ? null : JsonSerializer.Deserialize<List<DatasetRowFilterSpec>>(s.RowFilterJson, FilterJson),
                maps.Where(m => m.SourceId == s.Id)
                    .ToDictionary(m => columnCode[m.ColumnId], m => DatasetMapSpec.FromArgsJson(m.Kind, m.ArgsJson), StringComparer.OrdinalIgnoreCase),
                s.JoinsJson is null ? null : JsonSerializer.Deserialize<List<DatasetJoinSpec>>(s.JoinsJson, FilterJson),
                s.CalcSubjectCode,
                s.BaseJson is null ? null : JsonSerializer.Deserialize<DatasetBaseSpec>(s.BaseJson, FilterJson)))]);

        return new ReportDatasetRevisionSpec(datasetId, revision.Id, revision.Revision, revision.Status, spec, revision.RowVersion);
    }

    /// <summary>
    /// Форма відбору рядків і приєднань у базі — та, яку читає генератор: <c>[{"column":…,"op":…,"values":[…]}]</c> і
    /// <c>[{"alias":…,"kind":0,"target":{…},"keys":[{"source":…,"target":…,"from":…}]}]</c> (вид — числом).
    /// </summary>
    /// <summary>The same pairs as <c>rpt.fn_GasLevelRegistry</c>, which reads the level of a stored source.</summary>
    internal static readonly Dictionary<string, DatasetGasLevel> GasLevelRoles = new(StringComparer.Ordinal)
    {
        [FlertCompositionSchema.StreamRole] = DatasetGasLevel.Flow,
        [FlertCompositionSchema.CaseRole] = DatasetGasLevel.Variant,
        [FlertCompositionSchema.CompositionRole] = DatasetGasLevel.Component,
    };

    private static readonly JsonSerializerOptions FilterJson = new(JsonSerializerDefaults.Web);

    private void AddChildren(int revisionId, ReportDatasetSpec spec)
    {
        var columns = new Dictionary<string, ReportDatasetColumn>(StringComparer.OrdinalIgnoreCase);
        var ordinal = 0;
        foreach (var c in spec.Columns ?? [])
        {
            var column = new ReportDatasetColumn(
                revisionId, ++ordinal, c.Code, c.Kind, c.Name is { Count: > 0 } ? new LocalizedText(c.Name) : null, c.Note);
            columns[c.Code] = column;
            db.ReportDatasetColumns.Add(column);
        }

        ordinal = 0;
        foreach (var s in spec.Sources ?? [])
        {
            // integ-calc-pi-3: «зовнішній розрахунок» — лише код потоку; таблиці шаблону немає (CK_ReportDatasetSource_CalcSubject).
            var source = s.Shape == ReportDatasetSourceShape.CalcSubject
                ? ReportDatasetSource.ForCalcSubject(revisionId, ++ordinal, (s.CalcSubjectCode ?? string.Empty).Trim(), s.FromYearMonth, s.ToYearMonth)
                : ReportDatasetSource.HasBase(s.Shape)
                ? ReportDatasetSource.ForBase(
                    revisionId, ++ordinal, s.Shape, JsonSerializer.Serialize(s.Base?.WithTrimmedCodes(), FilterJson), s.FromYearMonth, s.ToYearMonth)
                : new ReportDatasetSource(
                    revisionId, ++ordinal, s.TemplateCode.Trim(), s.SheetCode.Trim(), s.TableCode.Trim(), s.Shape, s.FromYearMonth, s.ToYearMonth);
            source.SetOptions(
                s.Label,
                s.TemplateVersions is { Count: > 0 } ? JsonSerializer.Serialize(s.TemplateVersions) : null,
                s.RowFilter is { Count: > 0 } ? JsonSerializer.Serialize(s.RowFilter, FilterJson) : null,
                s.Succeeds);
            var joins = s.Joins?.Select(j => j with { Target = j.Target?.WithTrimmedCodes()! }).ToList();
            source.SetJoins(joins is { Count: > 0 } ? JsonSerializer.Serialize(joins, FilterJson) : null);
            db.ReportDatasetSources.Add(source);

            foreach (var (code, map) in s.Map ?? new Dictionary<string, DatasetMapSpec>())
            {
                // Відповідність на колонку, якої в описі немає, не зберігається: про неї скаже перевірка.
                if (columns.TryGetValue(code, out var column))
                {
                    db.ReportDatasetMaps.Add(new ReportDatasetMap(revisionId, source, column, map.Kind, map.ToArgsJson()));
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DatasetCalcSubject>> CalcSubjectsAsync(CancellationToken ct)
    {
        var subjects = await NotShadow().OrderBy(s => s.Code).ToListAsync(ct).ConfigureAwait(false);
        return await ToDatasetSubjectsAsync(subjects, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DatasetCalcSubjectDetail>> CalcSubjectDetailsAsync(IReadOnlyCollection<string> codes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(codes);
        var wanted = codes.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (wanted.Count == 0)
        {
            return [];
        }

        var subjects = await NotShadow().Where(s => wanted.Contains(s.Code)).ToListAsync(ct).ConfigureAwait(false);
        var ids = subjects.Select(s => s.Id).ToList();
        var columns = await db.CalcSubjectViewColumns.AsNoTracking().Where(c => ids.Contains(c.CalcSubjectId))
            .OrderBy(c => c.CalcSubjectId).ThenBy(c => c.Ordinal).ToListAsync(ct).ConfigureAwait(false);
        var dto = await ToDatasetSubjectsAsync(subjects, ct).ConfigureAwait(false);
        return [.. subjects.Zip(dto, (s, d) => new DatasetCalcSubjectDetail(
            d,
            [.. columns.Where(c => c.CalcSubjectId == s.Id).Select(c => new DatasetCalcSubjectColumn(c.ColumnName, c.Kind.ToString(), c.SourceName))]))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, int>> PermitTypeRegistriesAsync(IReadOnlyCollection<string> codes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(codes);
        var wanted = codes.ToList();
        return await db.PermitTypeDefs.AsNoTracking().Where(t => wanted.Contains(t.Code)).Select(t => new { t.Code, t.HeaderRegistryDefId })
            .ToDictionaryAsync(t => t.Code, t => t.HeaderRegistryDefId, StringComparer.OrdinalIgnoreCase, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DatasetPermitTableRegistry>> PermitTableRegistriesAsync(IReadOnlyCollection<string> permitTypes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(permitTypes);
        var wanted = permitTypes.ToList();
        return await db.PermitTypeDefs.AsNoTracking().Where(t => wanted.Contains(t.Code))
            .Join(db.PermitTypeTables.AsNoTracking(), t => t.Id, x => x.PermitTypeDefId, (t, x) => new DatasetPermitTableRegistry(t.Code, x.Code, x.RegistryDefId))
            .ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<DatasetGasLevel, string>> GasLevelRegistriesAsync(CancellationToken ct)
    {
        var found = await db.RegistryDefs.AsNoTracking().Where(r => GasLevelRoles.Keys.Contains(r.SystemRole!)).Select(r => new { r.SystemRole, r.Code })
            .ToListAsync(ct).ConfigureAwait(false);
        return found.ToDictionary(r => GasLevelRoles[r.SystemRole!], r => r.Code);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, int>> RegistryIdsAsync(IReadOnlyCollection<string> codes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(codes);
        var wanted = codes.ToList();
        var found = await db.RegistryDefs.AsNoTracking().Where(r => wanted.Contains(r.Code)).Select(r => new { r.Code, r.Id }).ToListAsync(ct).ConfigureAwait(false);
        return found.DistinctBy(r => r.Code, StringComparer.OrdinalIgnoreCase).ToDictionary(r => r.Code, r => r.Id, StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>> ShadowsAsync(IReadOnlyCollection<string> codes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(codes);
        var wanted = codes.ToList();
        return await db.CalcSubjects.AsNoTracking().Where(s => s.ShadowOfId != null && wanted.Contains(s.Code))
            .Join(db.CalcSubjects.AsNoTracking(), s => s.ShadowOfId, b => b.Id, (s, b) => new { s.Code, Base = b.Code })
            .ToDictionaryAsync(s => s.Code, s => s.Base, StringComparer.OrdinalIgnoreCase, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The streams without the shadows (<see cref="Domain.Entities.Calculations.CalcSubject.ShadowOfId"/>): a shadow has no <c>rpt.cs_</c> view and
    /// cannot be the source of a dataset.
    /// </summary>
    private IQueryable<Domain.Entities.Calculations.CalcSubject> NotShadow()
        => db.CalcSubjects.AsNoTracking().Where(s => s.ShadowOfId == null);

    private async Task<List<DatasetCalcSubject>> ToDatasetSubjectsAsync(List<Domain.Entities.Calculations.CalcSubject> subjects, CancellationToken ct)
    {
        var methodologyIds = subjects.Select(s => s.MethodologyId).OfType<int>().Distinct().ToList();
        var methodologies = await db.Methodologies.AsNoTracking().Where(m => methodologyIds.Contains(m.Id))
            .Select(m => new { m.Id, m.Code }).ToDictionaryAsync(m => m.Id, m => m.Code, ct).ConfigureAwait(false);
        return [.. subjects.Select(s => new DatasetCalcSubject(
            s.Code, s.Name, s.IsActive, s.PermitTypeCode, s.MethodologyId,
            s.MethodologyId is { } m ? methodologies.GetValueOrDefault(m) : null))];
    }

    private static bool IsUniqueViolation(DbUpdateException ex)
        => ex.InnerException is SqlException { Number: UniqueIndexViolation or UniqueConstraintViolation };

    /// <summary>A month column and the name of its value in a "month is a row" view.</summary>
    private sealed record MonthNameRow(int TableKey, string Code, string Name);
}
