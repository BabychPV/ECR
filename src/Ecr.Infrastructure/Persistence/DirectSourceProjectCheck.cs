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
        if (owners.Count == 0)
        {
            return (result, read);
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

            // R4: and the methodologies the approved months of the document were approved with.
            .Concat(from a in db.ApprovalStates.AsNoTracking()
                    where a.DocumentId == documentId && keys.Contains(a.PeriodKey) && a.Status == DocumentStatus.Approved
                    join s in db.SheetDefs.AsNoTracking() on a.SheetDefId equals s.Id
                    join f in db.ApprovedBindingSetItems.AsNoTracking() on a.ApprovedBindingSetId equals (int?)f.SetId
                    join v in db.MethodologyVersions.AsNoTracking() on f.MethodologyId equals v.MethodologyId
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
        if (versionTexts.Count == 0)
        {
            return (result, read);
        }

        var codesByVersion = versionTexts
            .GroupBy(t => t.TemplateVersionId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(t => t.Text).Distinct(StringComparer.Ordinal)
                    .SelectMany(text => Literal().Matches(text).Select(m => m.Groups["code"].Value))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        var (projectId, projectCode) = (owners[0].ProjectId, owners[0].ProjectCode);
        var codesByPeriod = owners
            .Where(o => codesByVersion.ContainsKey(o.VersionId))
            .GroupBy(o => o.PeriodKey)
            .ToDictionary(g => g.Key, g => codesByVersion[g.First().VersionId]);
        var allCodes = codesByPeriod.Values.SelectMany(c => c).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // Наявність документа шаблону-джерела в проєкті споживача за кожен рік — одним запитом (золотий проєкт — не джерело).
        var years = codesByPeriod.Keys.Select(k => k / 100).Distinct().ToList();
        var (first, last) = (years.Min() * 100, (years.Max() * 100) + 99);
        var present = (await (
                    from i in db.TableInstances.AsNoTracking()
                    where i.SheetCopyId == null && i.PeriodKeyValue >= first && i.PeriodKeyValue <= last
                    join doc in db.Documents.AsNoTracking() on i.DocumentId equals doc.Id
                    where doc.ProjectId == projectId
                    join project in db.Projects.AsNoTracking() on doc.ProjectId equals project.Id
                    where !project.ExcludeFromSources
                    join d in db.TableDefs.AsNoTracking() on i.TableDefId equals d.Id
                    join s in db.SheetDefs.AsNoTracking() on d.SheetDefId equals s.Id
                    join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                    join t in db.Templates.AsNoTracking() on v.TemplateId equals t.Id
                    where allCodes.Contains(t.Code)
                    select new { t.Code, Year = i.PeriodKeyValue / 100 })
                .Distinct()
                .ToListAsync(ct).ConfigureAwait(false))
            .Select(p => (p.Code.ToUpperInvariant(), p.Year))
            .ToHashSet();

        // ✎ project-window (етап 7, §10.6 п. 4): рік, перенесений в архів, у гарячих екземплярах порожній — документ-джерело
        // архівованого року шукається в `arc.TableInstance`, інакше перевірка хибно казала б «у проєкті немає джерела».
        // Лише читання архіву і лише коли гарячих немає (звичайний шлях зайвого звернення не платить).
        var absentYears = codesByPeriod
            .SelectMany(kv => kv.Value.Select(code => (Code: code.ToUpperInvariant(), Year: kv.Key / 100)))
            .Where(x => !present.Contains(x))
            .Select(x => x.Year)
            .Distinct()
            .ToList();
        if (absentYears.Count > 0)
        {
            var (afirst, alast) = (absentYears.Min() * 100, (absentYears.Max() * 100) + 99);
            var archivedDefs = await db.Database
                .SqlQuery<ArchivedInstance>($"""
                    SELECT DISTINCT a.TableDefId, a.PeriodKey / 100 AS [Year]
                    FROM arc.TableInstance a
                    JOIN doc.Document d ON d.Id = a.DocumentId
                    WHERE a.SheetCopyId IS NULL AND a.PeriodKey BETWEEN {afirst} AND {alast} AND d.ProjectId = {projectId}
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
                var excluded = await db.Projects.AsNoTracking()
                    .Where(p => p.Id == projectId).Select(p => p.ExcludeFromSources).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                if (!excluded)
                {
                    foreach (var a in archivedDefs)
                    {
                        if (codesOfDefs.TryGetValue(a.TableDefId, out var code))
                        {
                            present.Add((code.ToUpperInvariant(), a.Year));
                        }
                    }
                }
            }
        }

        foreach (var (periodKey, codes) in codesByPeriod)
        {
            result[periodKey] = (projectCode, [.. codes.Where(code => !present.Contains((code.ToUpperInvariant(), periodKey / 100)))]);
        }

        return (result, read);
    }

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
        return Rows(await FindManyAsync(db, documentId, periodKeys, ct).ConfigureAwait(false), periodKeys);
    }

    /// <summary>Рядки проблеми за вже прочитаним (<see cref="ReadAsync"/>).</summary>
    internal static List<SourceIssueRow> Rows(
        Dictionary<int, (string ProjectCode, IReadOnlyList<string> Missing)> found, IReadOnlyCollection<int> periodKeys)
    {
        var rows = new List<SourceIssueRow>();
        foreach (var periodKey in periodKeys.Distinct().Order())
        {
            if (!found.TryGetValue(periodKey, out var period))
            {
                continue;
            }

            rows.AddRange(period.Missing.Select(template => new SourceIssueRow(
                ISourceIssueReader.SourceProjectMissing, periodKey, periodKey % 100, periodKey, 0,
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
           select new Owner { PeriodKey = per.PeriodKeyValue, ProjectId = d.ProjectId, ProjectCode = p.Code, VersionId = pv.Id, Status = pv.Status, TemplateId = d.TemplateId ?? pv.TemplateId, PeriodKind = p.PeriodKind };

    private sealed class Owner
    {
        public int PeriodKey { get; init; }

        public int ProjectId { get; init; }

        public string ProjectCode { get; init; } = string.Empty;

        public int VersionId { get; init; }

        public TemplateVersionStatus Status { get; init; }

        public int TemplateId { get; init; }

        public PeriodKind PeriodKind { get; init; }
    }

    /// <summary>
    /// Літерал шаблону першого аргументу <c>DOCVALUE</c>: діалект шаблону й методології — одинарні лапки, скрипт — подвійні.
    /// </summary>
    [GeneratedRegex(@"DOCVALUE\s*\(\s*(?:'(?<code>[^']+)'|""(?<code>[^""]+)"")", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Literal();

    /// <summary>Рядок архівного екземпляра: таблиця й рік.</summary>
    private sealed record ArchivedInstance(int TableDefId, int Year);
}
