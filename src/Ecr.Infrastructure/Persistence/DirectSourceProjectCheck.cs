// src/Ecr.Infrastructure/Persistence/DirectSourceProjectCheck.cs
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.DocumentDependencies;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ hse400-direct-ref P1 (P-1130-HSE400-NOSRC, AC-4): формули версії документа за період кличуть
/// <c>DOCVALUE('&lt;шаблон&gt;', …)</c>, а в ПРОЄКТІ документа за рік документа цього шаблону немає — «немає даних» з
/// причиною і блок подання/затвердження (<see cref="DocumentSourceMonthGate"/>).
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Документ-джерело — той самий вибір, що в <see cref="SourceDocumentReader"/>: екземпляр таблиці шаблону-джерела в році
/// в документі проєкту, проєкт золотих тестів — не джерело. Версія без <c>DOCVALUE</c> — запити формул і нічого більше.
/// </para>
/// <para>
/// ✎ hse400-direct-ref P2 (AC-17): і методології, прив'язані до таблиць версії документа (активна <c>cfg.CalculationBinding</c>,
/// опубліковані версії), — формули й скрипт: <c>DOCVALUE</c> там без джерела давав би лише «немає даних» без блоку подання.
/// </para>
/// <para>
/// ✎ AC-18: ознака <c>DOCVALUE</c> — без регістру (колація <c>CI</c>; колація бази може бути регістрозалежною); усі періоди —
/// одним запитом текстів (і ще одним — наявність джерел, коли DOCVALUE є), а не два запити на період (річний Land — 24).
/// </para>
/// <para>
/// ⛔ AC-18, рішення щодо проєкту золотих тестів (<c>doc.Project.ExcludeFromSources</c>, no-hardcode-templates PR6): він джерелом НЕ
/// буває ніде (AC-10 — читач його не обирає), тож споживач із <c>DOCVALUE</c> у самому золотому проєкті отримує «немає даних»
/// і блок подання — чесно: числа там справді порожні (подати порожнє мовчки гірше). Золотий проєкт — синтетичний ввід
/// тестів паритету, не звітний; документи Land у ньому не подаються.
/// </para>
/// </remarks>
internal static partial class DirectSourceProjectCheck
{
    /// <summary>Скільки наборів текстів тримати; понад — кеш скидається цілком.</summary>
    internal const int MaxQueriedTexts = 64;

    private static readonly Ecr.Application.Common.BoundedCache<(string Scope, string Revision, string Versions), List<(int TemplateVersionId, string Text)>> QueriedTexts
        = new(MaxQueriedTexts);

    private static long _queriedTextLoads;

    /// <summary>Скільки разів тексти методологій довелось читати з бази (для тестів).</summary>
    internal static long QueriedTextLoads => Interlocked.Read(ref _queriedTextLoads);

    /// <summary>Шаблони-джерела, документа яких у проєкті документа за рік періоду немає; порожньо — перешкоди немає.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Код проєкту споживача і відсутні шаблони.</returns>
    public static async Task<(string ProjectCode, IReadOnlyList<string> Missing)> FindAsync(
        EcrDbContext db, long documentId, int periodKey, CancellationToken ct)
        => (await FindManyAsync(db, documentId, [periodKey], ct).ConfigureAwait(false))
            .GetValueOrDefault(periodKey, (string.Empty, []));

    /// <summary>Те саме для кількох періодів — сталою кількістю запитів (AC-18).</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periodKeys">Періоди.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Період → код проєкту й відсутні шаблони; період без версії — немає в словнику.</returns>
    public static async Task<Dictionary<int, (string ProjectCode, IReadOnlyList<string> Missing)>> FindManyAsync(
        EcrDbContext db, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
        => (await ReadAsync(db, documentId, periodKeys, ct).ConfigureAwait(false)).Found;

    /// <summary>Те саме разом із власниками періодів (шаблон, проєкт, періодичність) — панель проблем читає їх раз.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periodKeys">Періоди.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="mentions">Кеш текстів версій; <c>null</c> — без кешу.</param>
    /// <param name="revision">⚡ b32: ревізія графа залежностей — дозволяє кеш текстів методологій; <c>null</c> — без кешу.</param>
    internal static async Task<(Dictionary<int, (string ProjectCode, IReadOnlyList<string> Missing)> Found, List<OwnTemplate> Owners)> ReadAsync(
        EcrDbContext db, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct, FormulaMentionCache? mentions = null,
        string? revision = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(periodKeys);

        var result = new Dictionary<int, (string, IReadOnlyList<string>)>();
        var keys = periodKeys.Distinct().ToList();
        if (keys.Count == 0)
        {
            return (result, []);
        }

        // ⛔ b25: власники періодів (версія — функцією раз на період), потім тексти РІЗНИХ версій: доти обидва йшли одним
        // запитом, і тексти перечитувались на кожен період, а функція версії — на кожну пару «період × версія» (Land, 12
        // періодів: 113 520 викликів і 4,9 с на кожну панель проблем). Без періодів чи текстів звернень більше немає.
        var owners = await OwnersQuery(db, documentId, keys).ToListAsync(ct).ConfigureAwait(false);
        var read = owners.Select(o => new OwnTemplate(o.PeriodKey, o.TemplateId, o.PeriodKind, o.ProjectId)).ToList();
        if (owners.Exists(o => o.ApprovedOtherwise)
            && await HeldAsync(db, [.. owners.Select(o => o.VersionId).Distinct()], ct).ConfigureAwait(false) is { Count: > 0 } held)
        {
            var approvals = await ApprovalsAsync(
                db, db.Documents.AsNoTracking().Where(d => d.Id == documentId), held, keys.Min(), keys.Max(), ct).ConfigureAwait(false);
            foreach (var owner in owners)
            {
                owner.Held = [.. approvals.Where(a => a.PeriodKey == owner.PeriodKey && a.Set.VersionId == owner.VersionId).SelectMany(a => a.Set.Codes)];
            }
        }

        foreach (var (owner, absent) in await MissingAsync(db, owners, mentions, revision, ct).ConfigureAwait(false))
        {
            result.TryAdd(owner.PeriodKey, (owner.ProjectCode, absent));
        }

        return (result, read);
    }

    /// <summary>
    /// Source templates that have no document in the project of each owner in the year of its period: the same number of commands
    /// for any number of projects, versions and periods. An owner whose version reads no source document is not in the answer.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="owners">Versions of projects in periods.</param>
    /// <param name="mentions">Cache of version texts; <c>null</c> — no cache.</param>
    /// <param name="revision">Revision of the dependency graph: allows the cache of methodology texts; <c>null</c> — no cache.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<List<(Owner Owner, IReadOnlyList<string> Missing)>> MissingAsync(
        EcrDbContext db, IReadOnlyCollection<Owner> owners, FormulaMentionCache? mentions, string? revision, CancellationToken ct)
    {
        if (owners.Count == 0)
        {
            return [];
        }

        // Тексти з DOCVALUE: формули версії, формули й скрипт методологій з активною прив'язкою до її таблиць (AC-17).
        var versionIds = owners.Select(o => o.VersionId).Distinct().ToList();
        var bound = (from s in db.SheetDefs.AsNoTracking()
                     where versionIds.Contains(s.TemplateVersionId)
                     join t in db.TableDefs.AsNoTracking() on s.Id equals t.SheetDefId
                     join b in db.CalculationBindings.AsNoTracking() on t.Id equals b.TableDefId
                     where b.IsActive
                     join v in db.MethodologyVersions.AsNoTracking() on b.MethodologyId equals v.MethodologyId
                     where v.Status == TemplateVersionStatus.Published
                     select new { s.TemplateVersionId, v.Id })
            .Distinct();
        // ⚠ Формули незмінних версій — з кешу; чернетка незмінною не є, і її тексти йдуть тим самим запитом, що й методології
        // (стеля звернень `SubmissionTargetQueryCountTests`).
        var drafts = owners.Where(o => o.Status == TemplateVersionStatus.Draft).Select(o => o.VersionId).Distinct().ToList();
        var formulaTexts = await (mentions ?? new FormulaMentionCache())
            .GetAsync(db, [.. versionIds.Except(drafts)], Ecr.Expressions.Evaluation.SourceDocumentForms.Name, ct).ConfigureAwait(false);
        var texts = (from b in bound
                     join f in db.MethodologyFormulas.AsNoTracking() on b.Id equals f.MethodologyVersionId
                     where EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(f.Expression), MethodologyRegistryEdges.BinaryCollation), "%DOCVALUE%")
                     select new { b.TemplateVersionId, Text = f.Expression })
            .Concat(
                from b in bound
                join v in db.MethodologyVersions.AsNoTracking() on b.Id equals v.Id
                where v.ScriptText != null
                      && EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(v.ScriptText), MethodologyRegistryEdges.BinaryCollation), "%DOCVALUE%")
                select new { b.TemplateVersionId, Text = v.ScriptText! });
        if (drafts.Count > 0)
        {
            texts = texts.Concat(
                from s in db.SheetDefs.AsNoTracking()
                where drafts.Contains(s.TemplateVersionId)
                join t in db.TableDefs.AsNoTracking() on s.Id equals t.SheetDefId
                join f in db.FormulaDefs.AsNoTracking() on t.Id equals f.TableDefId
                where !f.IsDeleted && EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(f.Expression), MethodologyRegistryEdges.BinaryCollation), "%DOCVALUE%")
                select new { s.TemplateVersionId, Text = f.Expression });
        }

        // ⚡ b32 issues-source-batch: тексти методологій з DOCVALUE (повний скан формул і скриптів, десятки мс) — з кешу за ревізією
        // графа, коли викликач її назвав, чернеток немає і ми поза транзакцією; інакше читання, як доти.
        var cacheable = revision is not null && drafts.Count == 0
                        && db.Database.CurrentTransaction is null && System.Transactions.Transaction.Current is null;
        var connection = db.Database.GetDbConnection();
        var textsKey = (
            $"{connection.DataSource}|{connection.Database}",
            revision ?? string.Empty,
            string.Join(',', versionIds.Order()));
        if (!cacheable || !QueriedTexts.TryGetValue(textsKey, out var queriedTexts))
        {
            queriedTexts = [.. (await texts.ToListAsync(ct).ConfigureAwait(false)).Select(m => (m.TemplateVersionId, m.Text))];
            if (cacheable)
            {
                Interlocked.Increment(ref _queriedTextLoads);
                QueriedTexts.Set(textsKey, queriedTexts);
            }
        }

        var versionTexts = formulaTexts
            .SelectMany(v => v.Value.Select(f => (TemplateVersionId: v.Key, Text: f.Expression)))
            .Concat(queriedTexts)
            .ToList();
        if (versionTexts.Count == 0 && owners.All(o => o.Held.Count == 0))
        {
            return [];
        }

        var codesByVersion = versionTexts
            .GroupBy(t => t.TemplateVersionId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(t => t.Text).Distinct(StringComparer.Ordinal)
                    .SelectMany(text => Literal().Matches(text).Select(m => m.Groups["code"].Value))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        List<string> CodesOf(Owner o) => [.. (codesByVersion.GetValueOrDefault(o.VersionId) ?? []).Union(o.Held, StringComparer.OrdinalIgnoreCase)];
        var reading = owners.Where(o => codesByVersion.ContainsKey(o.VersionId) || o.Held.Count > 0).ToList();
        var projectIds = reading.Select(o => o.ProjectId).Distinct().ToList();
        var allCodes = codesByVersion.Values.Concat(owners.Select(o => o.Held)).SelectMany(c => c).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // Наявність документа шаблону-джерела в проєкті споживача за кожен рік — одним запитом (золотий проєкт — не джерело).
        var years = reading.Select(o => o.PeriodKey / 100).Distinct().ToList();
        var (first, last) = (years.Min() * 100, (years.Max() * 100) + 99);
        var present = (await (
                    from i in db.TableInstances.AsNoTracking()
                    where i.SheetCopyId == null && i.PeriodKeyValue >= first && i.PeriodKeyValue <= last
                    join doc in db.Documents.AsNoTracking() on i.DocumentId equals doc.Id
                    where projectIds.Contains(doc.ProjectId)
                    join project in db.Projects.AsNoTracking() on doc.ProjectId equals project.Id
                    where !project.ExcludeFromSources
                    join d in db.TableDefs.AsNoTracking() on i.TableDefId equals d.Id
                    join s in db.SheetDefs.AsNoTracking() on d.SheetDefId equals s.Id
                    join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                    join t in db.Templates.AsNoTracking() on v.TemplateId equals t.Id
                    where allCodes.Contains(t.Code)
                    select new { doc.ProjectId, t.Code, Year = i.PeriodKeyValue / 100 })
                .Distinct()
                .ToListAsync(ct).ConfigureAwait(false))
            .Select(p => (p.ProjectId, p.Code.ToUpperInvariant(), p.Year))
            .ToHashSet();

        // ✎ project-window (етап 7, §10.6 п. 4): рік, перенесений в архів, у гарячих екземплярах порожній — документ-джерело
        // архівованого року шукається в `arc.TableInstance`, інакше перевірка хибно казала б «у проєкті немає джерела».
        // Лише читання архіву і лише коли гарячих немає (звичайний шлях зайвого звернення не платить).
        var absentYears = reading
            .SelectMany(o => CodesOf(o).Select(code => (o.ProjectId, Code: code.ToUpperInvariant(), Year: o.PeriodKey / 100)))
            .Where(x => !present.Contains(x))
            .Select(x => x.Year)
            .Distinct()
            .ToList();
        if (absentYears.Count > 0)
        {
            var (afirst, alast) = (absentYears.Min() * 100, (absentYears.Max() * 100) + 99);
            var projectsJson = System.Text.Json.JsonSerializer.Serialize(projectIds);
            var archivedDefs = await db.Database
                .SqlQuery<ArchivedInstance>($"""
                    SELECT DISTINCT d.ProjectId, a.TableDefId, a.PeriodKey / 100 AS [Year]
                    FROM arc.TableInstance a
                    JOIN doc.Document d ON d.Id = a.DocumentId
                    WHERE a.SheetCopyId IS NULL AND a.PeriodKey BETWEEN {afirst} AND {alast}
                      AND d.ProjectId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({projectsJson}) AS j)
                    """)
                .ToListAsync(ct).ConfigureAwait(false);
            if (archivedDefs.Count > 0)
            {
                var defIds = archivedDefs.Select(a => a.TableDefId).Distinct().ToList();
                var codesOfDefs = await (
                        from d in db.TableDefs.AsNoTracking()
                        where defIds.Contains(d.Id)
                        join s in db.SheetDefs.AsNoTracking() on d.SheetDefId equals s.Id
                        join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                        join t in db.Templates.AsNoTracking() on v.TemplateId equals t.Id
                        select new { d.Id, t.Code })
                    .ToDictionaryAsync(x => x.Id, x => x.Code, ct).ConfigureAwait(false);
                // Проєкт, виключений із джерел (doc.Project.ExcludeFromSources, no-hardcode PR6), — не джерело, як і гарячий шлях.
                var excluded = (await db.Projects.AsNoTracking()
                        .Where(p => projectIds.Contains(p.Id) && p.ExcludeFromSources).Select(p => p.Id).ToListAsync(ct).ConfigureAwait(false))
                    .ToHashSet();
                foreach (var a in archivedDefs)
                {
                    if (!excluded.Contains(a.ProjectId) && codesOfDefs.TryGetValue(a.TableDefId, out var code))
                    {
                        present.Add((a.ProjectId, code.ToUpperInvariant(), a.Year));
                    }
                }
            }
        }

        return
        [
            .. reading.Select(o => (o, (IReadOnlyList<string>)
                [.. CodesOf(o).Where(code => !present.Contains((o.ProjectId, code.ToUpperInvariant(), o.PeriodKey / 100)))])),
        ];
    }

    /// <summary>
    /// R4: the results of an approved month came from the methodologies it was approved with. Here are the sets of approvals with a
    /// methodology that reads a source document and is bound to no table of the version any more; usually none. Not cached by the revision of the
    /// graph: an approval does not change it.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="versionIds">Template versions; <c>null</c> — all.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<List<HeldSources>> HeldAsync(EcrDbContext db, IReadOnlyCollection<int>? versionIds, CancellationToken ct)
    {
        var all = versionIds is null;
        var ids = versionIds?.ToList() ?? [];
        var held = (from g in db.ApprovedBindingSets.AsNoTracking()
                    join s in db.SheetDefs.AsNoTracking() on g.SheetDefId equals s.Id
                    where all || ids.Contains(s.TemplateVersionId)
                    join p in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals p.Id
                    join f in db.ApprovedBindingSetItems.AsNoTracking() on g.Id equals f.SetId
                    where !(from b in db.CalculationBindings
                            where b.IsActive && b.MethodologyId == f.MethodologyId
                            join t in db.TableDefs on b.TableDefId equals t.Id
                            join o in db.SheetDefs on t.SheetDefId equals o.Id
                            where o.TemplateVersionId == s.TemplateVersionId
                            select b.Id).Any()
                    join v in db.MethodologyVersions.AsNoTracking() on f.MethodologyId equals v.MethodologyId
                    where v.Status == TemplateVersionStatus.Published
                    select new { SetId = g.Id, p.TemplateId, s.TemplateVersionId, v.Id })
            .Distinct();
        var texts = await (from h in held
                           join f in db.MethodologyFormulas.AsNoTracking() on h.Id equals f.MethodologyVersionId
                           where EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(f.Expression), MethodologyRegistryEdges.BinaryCollation), "%DOCVALUE%")
                           select new { h.SetId, h.TemplateId, h.TemplateVersionId, Text = f.Expression })
            .Concat(
                from h in held
                join v in db.MethodologyVersions.AsNoTracking() on h.Id equals v.Id
                where v.ScriptText != null
                      && EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(v.ScriptText), MethodologyRegistryEdges.BinaryCollation), "%DOCVALUE%")
                select new { h.SetId, h.TemplateId, h.TemplateVersionId, Text = v.ScriptText! })
            .ToListAsync(ct).ConfigureAwait(false);
        return
        [
            .. texts
                .GroupBy(t => (t.SetId, t.TemplateId, t.TemplateVersionId))
                .Select(g => new HeldSources(
                    g.Key.SetId, g.Key.TemplateId, g.Key.TemplateVersionId,
                    [
                        .. g.SelectMany(t => Literal().Matches(t.Text).Select(m => m.Groups["code"].Value))
                            .Distinct(StringComparer.OrdinalIgnoreCase),
                    ]))
                .Where(h => h.Codes.Count > 0),
        ];
    }

    /// <summary>Which months of the documents are approved with one of the sets.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documents">Documents.</param>
    /// <param name="held">Sets of <see cref="HeldAsync"/>.</param>
    /// <param name="first">First period.</param>
    /// <param name="last">Last period.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<List<HeldMonth>> ApprovalsAsync(
        EcrDbContext db, IQueryable<Domain.Entities.Documents.Document> documents, IReadOnlyCollection<HeldSources> held, int first, int last,
        CancellationToken ct)
    {
        var sets = held.ToDictionary(h => h.SetId);
        var ids = sets.Keys.ToList();
        var rows = await (
                from a in db.ApprovalStates.AsNoTracking()
                where a.Status == DocumentStatus.Approved && a.ApprovedBindingSetId != null && ids.Contains(a.ApprovedBindingSetId.Value)
                      && a.PeriodKey >= first && a.PeriodKey <= last
                join d in documents on a.DocumentId equals d.Id
                select new { a.DocumentId, d.ProjectId, a.PeriodKey, SetId = a.ApprovedBindingSetId!.Value })
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        return rows.ConvertAll(r => new HeldMonth(r.DocumentId, r.ProjectId, r.PeriodKey, sets[r.SetId]));
    }

    /// <summary>Source templates read by the methodologies of an approved set that are not bound any more.</summary>
    /// <param name="SetId">Set.</param>
    /// <param name="TemplateId">Template of the sheet.</param>
    /// <param name="VersionId">Template version of the sheet.</param>
    /// <param name="Codes">Source templates.</param>
    internal sealed record HeldSources(int SetId, int TemplateId, int VersionId, IReadOnlyList<string> Codes);

    /// <summary>A month of a document approved with such a set.</summary>
    /// <param name="DocumentId">Document.</param>
    /// <param name="ProjectId">Its project.</param>
    /// <param name="PeriodKey">Period.</param>
    /// <param name="Set">Set.</param>
    internal sealed record HeldMonth(long DocumentId, int ProjectId, int PeriodKey, HeldSources Set);

    /// <summary>Перший рядок «у проєкті немає джерела» разом із власниками періоду (ворота подання читають їх раз).</summary>
    internal static async Task<(UnapprovedSourceMonth? Missing, List<OwnTemplate> Owners)> FirstMissingWithOwnersAsync(
        EcrDbContext db, long documentId, int periodKey, CancellationToken ct, FormulaMentionCache? mentions = null,
        string? revision = null)
    {
        var (found, owners) = await ReadAsync(db, documentId, [periodKey], ct, mentions, revision).ConfigureAwait(false);
        var (projectCode, missing) = found.GetValueOrDefault(periodKey, (string.Empty, []));
        return (
            missing.Count == 0 ? null : new UnapprovedSourceMonth(0, periodKey, projectCode, missing[0], SourceProjectMissing: true),
            owners);
    }

    /// <summary>Рядки проблеми <see cref="ISourceIssueReader.SourceProjectMissing"/> за періоди (один на період і шаблон).</summary>
    public static async Task<IReadOnlyList<SourceIssueRow>> IssuesAsync(
        EcrDbContext db, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var (found, owners) = await ReadAsync(db, documentId, periodKeys, ct).ConfigureAwait(false);
        return Rows(found, owners, periodKeys);
    }

    /// <summary>Рядки проблеми за вже прочитаним (<see cref="ReadAsync"/>).</summary>
    internal static List<SourceIssueRow> Rows(
        Dictionary<int, (string ProjectCode, IReadOnlyList<string> Missing)> found, List<OwnTemplate> owners,
        IReadOnlyCollection<int> periodKeys)
    {
        var rows = new List<SourceIssueRow>();
        var kinds = owners.DistinctBy(o => o.PeriodKey).ToDictionary(o => o.PeriodKey, o => o.PeriodKind);
        foreach (var periodKey in periodKeys.Distinct().Order())
        {
            if (!found.TryGetValue(periodKey, out var period))
            {
                continue;
            }

            // F242: the first month of the period: April for the second quarter. The number of a period is a month only in a project of months.
            var number = periodKey % 100;
            var month = DocumentSourceGate.OwnedMonths(kinds[periodKey], number).FirstOrDefault(number);
            rows.AddRange(period.Missing.Select(template => new SourceIssueRow(
                ISourceIssueReader.SourceProjectMissing, periodKey, month, ((periodKey / 100) * 100) + month, 0,
                period.ProjectCode, template, null, null)));
        }

        return rows;
    }

    /// <summary>Версія документа й проєкт за кожен період, заведений у <c>doc.Period</c> (у продукті — кожен період документа).</summary>
    private static IQueryable<Owner> OwnersQuery(EcrDbContext db, long documentId, List<int> keys)
        => from d in db.Documents.AsNoTracking()
           where d.Id == documentId
           join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
           join per in db.Periods.AsNoTracking() on d.ProjectId equals per.ProjectId
           where keys.Contains(per.PeriodKeyValue)
           from pv in db.TemplateVersions.AsNoTracking()
           where pv.Id == (d.TemplateId == null
               ? EcrDbContext.VersionOf(d.ProjectId, per.PeriodKeyValue)
               : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, per.PeriodKeyValue))
           select new Owner { PeriodKey = per.PeriodKeyValue, ProjectId = d.ProjectId, ProjectCode = p.Code, VersionId = pv.Id, Status = pv.Status, TemplateId = d.TemplateId ?? pv.TemplateId, PeriodKind = p.PeriodKind,
               ApprovedOtherwise = (from a in db.ApprovalStates
                                    where a.DocumentId == documentId && a.PeriodKey == per.PeriodKeyValue && a.Status == DocumentStatus.Approved
                                    join f in db.ApprovedBindingSetItems on a.ApprovedBindingSetId equals (int?)f.SetId
                                    where !db.CalculationBindings.Any(b => b.TableDefId == f.TableDefId && b.MethodologyId == f.MethodologyId && b.IsActive)
                                    select f.SetId).Any(),
           };

    /// <summary>Version of a project in a period.</summary>
    internal sealed class Owner
    {
        public int PeriodKey { get; init; }

        public int ProjectId { get; init; }

        public string ProjectCode { get; init; } = string.Empty;

        public int VersionId { get; init; }

        public TemplateVersionStatus Status { get; init; }

        public int TemplateId { get; init; }

        public PeriodKind PeriodKind { get; init; }

        /// <summary>
        /// The month of the asked document was approved with a methodology that is not bound to the table any more: only then its approval is
        /// asked about sources (<see cref="HeldAsync"/>), so other months cost no command more.
        /// </summary>
        public bool ApprovedOtherwise { get; init; }

        /// <summary>Set for one document whose approval holds sources of its own; <c>null</c> — any document of the project and template.</summary>
        public long? DocumentId { get; init; }

        /// <summary>Source templates that only the approval of the month still reads (<see cref="HeldAsync"/>).</summary>
        public IReadOnlyList<string> Held { get; set; } = [];

        /// <summary>The same month for one document of the project.</summary>
        public Owner Of(long documentId, IReadOnlyList<string> held) => new()
        {
            PeriodKey = PeriodKey, ProjectId = ProjectId, ProjectCode = ProjectCode, VersionId = VersionId, Status = Status,
            TemplateId = TemplateId, PeriodKind = PeriodKind, DocumentId = documentId, Held = held,
        };
    }

    /// <summary>
    /// Літерал шаблону першого аргументу <c>DOCVALUE</c>: діалект шаблону й методології — одинарні лапки, скрипт — подвійні.
    /// </summary>
    [GeneratedRegex(@"DOCVALUE\s*\(\s*(?:'(?<code>[^']+)'|""(?<code>[^""]+)"")", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Literal();

    /// <summary>Рядок архівного екземпляра: таблиця й рік.</summary>
    private sealed record ArchivedInstance(int ProjectId, int TableDefId, int Year);
}
