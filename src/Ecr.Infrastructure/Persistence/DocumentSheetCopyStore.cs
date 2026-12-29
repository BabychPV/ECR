using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IDocumentSheetCopyStore"/> над <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// ⛔ Жодний зовнішній ключ не має <c>ON DELETE CASCADE</c>, тож видалення копії — явне, від листя до кореня й ПО ПЕРІОДАХ
/// (рівність за <c>PeriodKey</c> дає відсічку партицій, як у <see cref="DocumentDeletionStore"/>). Зрізи подань
/// (<c>calc.SubmissionSnapshot</c>) без зовнішнього ключа на копію й лишаються (Q2: історія переживає видалення).
/// </remarks>
public sealed class DocumentSheetCopyStore(EcrDbContext db) : IDocumentSheetCopyStore
{
    /// <summary>Номер першої копії в групі (оригінал — 1).</summary>
    private const short FirstCopyOrdinal = Ecr.Domain.Entities.Documents.DocumentSheet.OriginalOrdinal + 1;

    /// <inheritdoc />
    public async Task<IReadOnlyList<SheetCopyGroupInfo>> ListGroupsAsync(long documentId, CancellationToken ct)
    {
        // ✎ B2 L4 (знахідка 8): код аркуша — щоб читач періоду на СТАРІЙ версії знаходив групу за кодом, а не за Id чинної.
        var rows = await (
                from s in db.DocumentSheets.AsNoTracking()
                where s.DocumentId == documentId
                join def in db.SheetDefs.AsNoTracking() on s.SheetDefId equals def.Id
                select new GroupRow(s.DocumentId, s.Id, s.SheetDefId, s.CopyOfId, s.CopyOrdinal, s.NameOverrideL10n, def.Code))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return GroupsOf(rows);
    }

    /// <inheritdoc />
    /// <remarks>✎ integ-calc-trigger-batch: той самий запит і те саме складання груп, що <see cref="ListGroupsAsync"/>, — документи множиною.</remarks>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<SheetCopyGroupInfo>>> ListGroupsOfDocumentsAsync(
        IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var ids = documentIds.Distinct().ToList();
        var rows = ids.Count == 0
            ? []
            : await (
                    from s in db.DocumentSheets.AsNoTracking()
                    where ids.Contains(s.DocumentId)
                    join def in db.SheetDefs.AsNoTracking() on s.SheetDefId equals def.Id
                    select new GroupRow(s.DocumentId, s.Id, s.SheetDefId, s.CopyOfId, s.CopyOrdinal, s.NameOverrideL10n, def.Code))
                .ToListAsync(ct)
                .ConfigureAwait(false);
        var byDocument = rows.ToLookup(r => r.DocumentId);
        return ids.ToDictionary(id => id, id => GroupsOf([.. byDocument[id]]));
    }

    private sealed record GroupRow(
        long DocumentId, long Id, int SheetDefId, long? CopyOfId, short CopyOrdinal, LocalizedText? NameOverrideL10n, string Code);

    private static IReadOnlyList<SheetCopyGroupInfo> GroupsOf(List<GroupRow> rows)
    {
        var copiesOf = rows.Where(r => r.CopyOfId != null)
            .GroupBy(r => r.CopyOfId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.CopyOrdinal).Select(r => new SheetCopyOrdinal(r.Id, r.CopyOrdinal)).ToList());

        return
        [
            .. rows.Where(r => r.CopyOfId == null)
                .Select(r => new SheetCopyGroupInfo(
                    r.SheetDefId, r.NameOverrideL10n, copiesOf.GetValueOrDefault(r.Id) ?? [], r.Code))
                .Where(g => g.NameOverride is not null || g.Copies.Count > 0),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, int>> ChatMessageCountsAsync(long documentId, CancellationToken ct)
        => await db.TableDiscussions.AsNoTracking()
            .Where(s => s.DocumentId == documentId && s.SheetCopyKey != 0 && s.MessageCount > 0)
            .GroupBy(s => s.SheetCopyKey)
            .Select(g => new { g.Key, Count = g.Sum(s => s.MessageCount) })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<int> DeleteChatAsync(long documentId, long sheetCopyId, CancellationToken ct)
    {
        var live = await db.TableDiscussions.AsNoTracking()
            .Where(s => s.DocumentId == documentId && s.SheetCopyKey == sheetCopyId)
            .SumAsync(s => (int?)s.MessageCount, ct)
            .ConfigureAwait(false) ?? 0;

        // Листя → корінь (усі FK без каскаду): згадки, позначки, повідомлення, зведення.
        await db.TableDiscussionMentions
            .Where(m => m.DocumentId == documentId && m.SheetCopyKey == sheetCopyId)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.TableDiscussionReads
            .Where(r => r.DocumentId == documentId && r.SheetCopyKey == sheetCopyId)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.TableDiscussionMessages
            .Where(m => m.DocumentId == documentId && m.SheetCopyKey == sheetCopyId)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.TableDiscussions
            .Where(s => s.DocumentId == documentId && s.SheetCopyKey == sheetCopyId)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);

        return live;
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<int>?> PeriodsWithInstancesAsync(
        long documentId, IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableDefIds);

        var ids = tableDefIds.ToList();
        var keys = await db.TableInstances.AsNoTracking()
            .Where(i => i.DocumentId == documentId && ids.Contains(i.TableDefId))
            .Select(i => i.PeriodKeyValue)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return keys.ToHashSet();
    }

    /// <inheritdoc />
    public async Task<SheetCopyGroup?> FindGroupAsync(long documentId, int sheetDefId, CancellationToken ct)
    {
        var original = await db.DocumentSheets.AsNoTracking()
            .Where(s => s.DocumentId == documentId && s.SheetDefId == sheetDefId && s.CopyOfId == null)
            .Select(s => new { s.Id, s.SheetDefId, s.NameOverrideL10n })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        // ✎ B2 L4 (знахідка 8): Id із версії періоду ДО переносу «з місяця» (клієнт бере його з переліку таблиць цього
        // періоду) не збігається з Id у складі (перенос переписав склад на чинну версію). Аркуш той самий, якщо код той
        // самий і версії одного шаблону — як `HasSheetAsync`.
        original ??= await (
                from s in db.DocumentSheets.AsNoTracking()
                where s.DocumentId == documentId && s.CopyOfId == null
                join own in db.SheetDefs.AsNoTracking() on s.SheetDefId equals own.Id
                join given in db.SheetDefs.AsNoTracking() on own.Code equals given.Code
                where given.Id == sheetDefId
                      && db.TemplateVersions.Any(a => a.Id == own.TemplateVersionId
                          && db.TemplateVersions.Any(b => b.Id == given.TemplateVersionId && b.TemplateId == a.TemplateId))
                select new { s.Id, s.SheetDefId, s.NameOverrideL10n })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (original is null)
        {
            return null;
        }

        var count = await db.DocumentSheets.AsNoTracking()
            .CountAsync(s => s.CopyOfId == original.Id, ct)
            .ConfigureAwait(false);

        return new SheetCopyGroup(original.Id, original.SheetDefId, original.NameOverrideL10n, count);
    }

    /// <inheritdoc />
    public async Task<SheetCopyRef?> FindAsync(long documentId, long sheetCopyId, CancellationToken ct)
        => await db.DocumentSheets.AsNoTracking()
            .Where(s => s.Id == sheetCopyId && s.DocumentId == documentId)
            .Select(s => new SheetCopyRef(s.Id, s.CopyOfId ?? s.Id, s.SheetDefId, s.CopyOrdinal, s.CopyOfId != null))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<(long SheetCopyId, short Ordinal)> AddCopyAsync(long documentId, int sheetDefId, CancellationToken ct)
    {
        var original = await db.DocumentSheets
            .FirstAsync(s => s.DocumentId == documentId && s.SheetDefId == sheetDefId && s.CopyOfId == null, ct)
            .ConfigureAwait(false);

        // Наступний номер — за найбільшим наявним (а не за кількістю): структура під винятковим блокуванням, номери
        // щільні (видалення перенумеровує), але max безпечний і за такої гонки, яку блокування мало б виключити.
        var last = await db.DocumentSheets.AsNoTracking()
            .Where(s => s.CopyOfId == original.Id)
            .Select(s => (short?)s.CopyOrdinal)
            .MaxAsync(ct)
            .ConfigureAwait(false);

        var copy = original.CreateCopy((short)Math.Max(FirstCopyOrdinal, (last ?? 1) + 1));
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return (copy.Id, copy.CopyOrdinal);
    }

    /// <inheritdoc />
    public async Task RenameGroupAsync(long documentId, int sheetDefId, LocalizedText name, CancellationToken ct)
    {
        var original = await db.DocumentSheets
            .FirstAsync(s => s.DocumentId == documentId && s.SheetDefId == sheetDefId && s.CopyOfId == null, ct)
            .ConfigureAwait(false);

        original.Rename(name);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<SheetCopyWorkflowBlock?> FindBlockingStateAsync(
        long documentId, long sheetCopyId, CancellationToken ct)
    {
        // UPDLOCK + HOLDLOCK: паралельне подання не вставить новий стан цієї копії, доки триває видалення.
        var states = await db.ApprovalStates
            .FromSql($"""
                SELECT * FROM wf.ApprovalState WITH (UPDLOCK, HOLDLOCK)
                WHERE DocumentId = {documentId} AND SheetCopyId = {sheetCopyId}
                """)
            .AsNoTracking()
            .Where(s => s.Status == DocumentStatus.Submitted || s.Status == DocumentStatus.Approved)
            .OrderBy(s => s.PeriodKey)
            .Select(s => new SheetCopyWorkflowBlock(s.PeriodKey, s.Status))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (states is not null)
        {
            return states;
        }

        // Дані копії в заархівованому році (arc.TableInstance): видалення лишило б сиріт, і відновлення року впало б на
        // зовнішньому ключі. Заархівований рік — закрита історія, тож це та сама відмова, що й для затвердженої копії.
        var archived = await db.Database
            .SqlQuery<int>($"""
                SELECT TOP (1) PeriodKey AS Value FROM arc.TableInstance
                WHERE DocumentId = {documentId} AND SheetCopyId = {sheetCopyId}
                ORDER BY PeriodKey
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return archived.Count > 0 ? new SheetCopyWorkflowBlock(archived[0], DocumentStatus.Approved) : null;
    }

    /// <inheritdoc />
    public async Task<int> DeleteCopyAsync(long documentId, long sheetCopyId, CancellationToken ct)
    {
        var periodKeys = await db.TableInstances.AsNoTracking()
            .Where(i => i.DocumentId == documentId && i.SheetCopyId == sheetCopyId)
            .Select(i => i.PeriodKeyValue)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var cells = 0;

        // ⚠ По одному періоду на набір DELETE: рівність за PeriodKey — відсічка партицій у кожному запиті
        // (той самий прийом, що в DocumentDeletionStore.DeleteAsync).
        foreach (var key in periodKeys.Order())
        {
            var instances = db.TableInstances.Where(
                i => i.PeriodKeyValue == key && i.DocumentId == documentId && i.SheetCopyId == sheetCopyId);
            var rows = db.TableRows.Where(
                r => r.PeriodKeyValue == key && instances.Any(i => i.Id == r.TableInstanceId));

            cells += await db.CellValues
                .Where(c => c.PeriodKeyValue == key && rows.Any(r => r.Id == c.TableRowId))
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.CellStyles
                .Where(s => s.PeriodKeyValue == key && rows.Any(r => r.Id == s.TableRowId))
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.CellFormulaOverrides
                .Where(o => o.PeriodKeyValue == key && instances.Any(i => i.Id == o.TableInstanceId))
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.RowWindowValues
                .Where(v => v.PeriodKey == key && instances.Any(i => i.Id == v.TableInstanceId))
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);

            // ✎ D-603: значення PI комірок копії (без зовнішнього ключа на екземпляр).
            await db.CellSourceValues
                .Where(v => v.PeriodKey == key && instances.Any(i => i.Id == v.TableInstanceId))
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.WaitingCellValues
                .Where(v => v.PeriodKey == key && instances.Any(i => i.Id == v.TableInstanceId))
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);

            await rows.ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        // ⛔ D-3: історія дозволів копії (J01) — зовнішнього ключа на копію немає. Частини — по одному періоду
        // (відсічка партицій); періоди — з самих частин (поділ може лежати в місяці, де екземплярів копії вже немає).
        var partPeriods = await db.CellPermitParts.AsNoTracking()
            .Where(p => p.DocumentId == documentId && p.SheetCopyId == sheetCopyId)
            .Select(p => p.PeriodKeyValue).Distinct().ToListAsync(ct).ConfigureAwait(false);
        foreach (var key in partPeriods.Order())
        {
            await db.CellPermitParts
                .Where(p => p.PeriodKeyValue == key && p.DocumentId == documentId && p.SheetCopyId == sheetCopyId)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        await db.PermitSegments
            .Where(s => s.DocumentId == documentId && s.SheetCopyId == sheetCopyId)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // Журнал подій і стани копії (зрізи подань лишаються — без зовнішнього ключа).
        await db.ApprovalEvents
            .Where(e => e.DocumentId == documentId && e.SheetCopyId == sheetCopyId)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // R4: the hidden rows and the late columns of an approval go before it (foreign keys without cascade), in one command.
        await db.Database.ExecuteSqlAsync(
            $"""
            DELETE h FROM wf.ApprovedHiddenRow AS h JOIN wf.ApprovalState AS s ON s.Id = h.ApprovalStateId
             WHERE s.DocumentId = {documentId} AND s.SheetCopyId = {sheetCopyId};
            DELETE c FROM wf.ApprovedLateColumn AS c JOIN wf.ApprovalState AS s ON s.Id = c.ApprovalStateId
             WHERE s.DocumentId = {documentId} AND s.SheetCopyId = {sheetCopyId};
            """,
            ct).ConfigureAwait(false);
        await db.ApprovalStates
            .Where(s => s.DocumentId == documentId && s.SheetCopyId == sheetCopyId)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);

        await DeleteResultsAndInstancesAsync(documentId, sheetCopyId, periodKeys, ct).ConfigureAwait(false);

        // AN-69: поточні проблеми розрахунку цієї копії.
        await db.CalculationIssues
            .Where(i => i.DocumentId == documentId && i.SheetCopyId == sheetCopyId)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);

        var removed = await db.DocumentSheets.AsNoTracking()
            .Where(s => s.Id == sheetCopyId && s.DocumentId == documentId && s.CopyOfId != null)
            .Select(s => new { s.CopyOfId })
            .FirstAsync(ct)
            .ConfigureAwait(false);
        await db.DocumentSheets
            .Where(s => s.Id == sheetCopyId)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // Перенумерація «щільно»: 3→2. Уніфікований унікальний індекс (CopyOfId, CopyOrdinal) — тож по одному запису
        // за зростанням, кожен у свій SaveChanges (номер, що звільнився, вільний до наступного кроку).
        var rest = await db.DocumentSheets
            .Where(s => s.CopyOfId == removed.CopyOfId)
            .OrderBy(s => s.CopyOrdinal)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var expected = FirstCopyOrdinal;
        foreach (var copy in rest)
        {
            if (copy.CopyOrdinal != expected)
            {
                copy.Renumber(expected);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            expected++;
        }

        return cells;
    }

    /// <summary>
    /// I24: the calculated numbers of the copy have no key to its tables; left behind, the reports would add them up without a sheet.
    /// </summary>
    /// <remarks>
    /// ⛔ A calculation may have read the copy before its deletion and write the numbers after it. The one point both sides meet at is the row
    /// of the copy in <c>doc.DocumentSheet</c>: here it is taken exclusively, a run that becomes current reads it with a shared lock until its
    /// commit (<see cref="CalculationResultStore.SwitchCurrentRunAsync"/>). The run is first: the deletion waits and then sees all its numbers.
    /// The deletion is first: the run waits, finds the copy gone and leaves its numbers out. It may already hold numbers it took over and has
    /// not committed; they are skipped here (READPAST), or the two would wait for each other. An edit never takes this row.
    /// All copies of the group are taken, in the order of their ids as the run does: the ones after the deleted copy get a new number at the end.
    /// Taken late, after everything else that is deleted: from here on the deletion waits for nothing a run holds.
    /// </remarks>
    private async Task DeleteResultsAndInstancesAsync(long documentId, long sheetCopyId, List<int> periodKeys, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync(
            $"""
            DECLARE @locked int;
            SELECT @locked = COUNT(ds.CopyOrdinal)
              FROM (SELECT TOP (2147483647) g.Id FROM doc.DocumentSheet AS me JOIN doc.DocumentSheet AS g ON g.CopyOfId = me.CopyOfId
                     WHERE me.Id = {sheetCopyId} ORDER BY g.Id) AS copies
             INNER LOOP JOIN doc.DocumentSheet AS ds WITH (XLOCK, HOLDLOCK, ROWLOCK, FORCESEEK (PK_DocumentSheet (Id))) ON ds.Id = copies.Id
            OPTION (FORCE ORDER);
            """,
            ct).ConfigureAwait(false);

        foreach (var key in periodKeys.Order())
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                DELETE cr FROM calc.CalculationResult AS cr WITH (READPAST, ROWLOCK)
                 WHERE cr.PeriodKey = {key} AND cr.DocumentId = {documentId}
                   AND cr.TableInstanceId IN (SELECT ti.Id FROM doc.TableInstance AS ti
                                               WHERE ti.PeriodKey = {key} AND ti.DocumentId = {documentId} AND ti.SheetCopyId = {sheetCopyId});
                """,
                ct).ConfigureAwait(false);
            await db.TableInstances
                .Where(i => i.PeriodKeyValue == key && i.DocumentId == documentId && i.SheetCopyId == sheetCopyId)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }
    }
}
