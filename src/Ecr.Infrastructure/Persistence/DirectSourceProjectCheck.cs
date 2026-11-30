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
/// ⚠ Документ-джерело — той самий вибір, що в <see cref="Hse400DocumentReader"/>: екземпляр таблиці шаблону-джерела в році
/// в документі проєкту, проєкт золотих тестів — не джерело. Версія без <c>DOCVALUE</c> — запити формул і нічого більше.
/// </para>
/// <para>
/// ✎ hse400-direct-ref P2 (AC-17): і методології, прив'язані до таблиць версії документа (активна <c>cfg.CalculationBinding</c>,
/// опубліковані версії), — формули й скрипт: <c>DOCVALUE</c> там без джерела давав би лише «немає даних» без блоку подання.
/// </para>
/// <para>
/// ✎ AC-18: ознака <c>DOCVALUE</c> — без регістру (колація <c>CI</c>; колація бази може бути регістрозалежною); усі періоди —
/// сталою кількістю запитів (версії періодів, формули шаблону, формули й скрипти методологій, наявність джерел), а не два
/// запити на період (річний Land — 24).
/// </para>
/// <para>
/// ⛔ AC-18, рішення щодо проєкту золотих тестів (<see cref="Hse400CompositionMapping.GoldProjectCode"/>): він джерелом НЕ
/// буває ніде (AC-10 — читач його не обирає), тож споживач із <c>DOCVALUE</c> у самому золотому проєкті отримує «немає даних»
/// і блок подання — чесно: числа там справді порожні (подати порожнє мовчки гірше). Золотий проєкт — синтетичний ввід
/// тестів паритету, не звітний; документи Land у ньому не подаються.
/// </para>
/// </remarks>
internal static partial class DirectSourceProjectCheck
{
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
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(periodKeys);

        var result = new Dictionary<int, (string, IReadOnlyList<string>)>();
        var keys = periodKeys.Distinct().ToList();
        if (keys.Count == 0)
        {
            return result;
        }

        var owners = await OwnersAsync(db, documentId, keys, ct).ConfigureAwait(false);
        if (owners.Count == 0)
        {
            return result;
        }

        var projectId = owners[0].ProjectId;
        var projectCode = owners[0].ProjectCode;
        var versionIds = owners.Select(o => o.VersionId).Distinct().ToList();

        // Формули шаблону версій періодів, що згадують DOCVALUE (без регістру).
        var templateFormulas = await (
                from f in db.FormulaDefs.AsNoTracking()
                where !f.IsDeleted
                      && EF.Functions.Like(EF.Functions.Collate(f.Expression, MethodologyRegistryEdges.CaseInsensitiveCollation), "%DOCVALUE%")
                join t in db.TableDefs.AsNoTracking() on f.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                where versionIds.Contains(s.TemplateVersionId)
                select new { s.TemplateVersionId, Text = f.Expression })
            .ToListAsync(ct).ConfigureAwait(false);

        // ✎ AC-17: методології, прив'язані до таблиць версій періодів (активна прив'язка), — опубліковані версії, формули й скрипт.
        var methodologyIds = await (
                from b in db.CalculationBindings.AsNoTracking()
                where b.IsActive
                join t in db.TableDefs.AsNoTracking() on b.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                where versionIds.Contains(s.TemplateVersionId)
                select new { s.TemplateVersionId, b.MethodologyId })
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        var methodologyTexts = new List<(int MethodologyId, string Text)>();
        if (methodologyIds.Count > 0)
        {
            var ids = methodologyIds.Select(m => m.MethodologyId).Distinct().ToList();
            methodologyTexts.AddRange((await (
                    from v in db.MethodologyVersions.AsNoTracking()
                    where ids.Contains(v.MethodologyId) && v.Status == TemplateVersionStatus.Published
                    join f in db.MethodologyFormulas.AsNoTracking() on v.Id equals f.MethodologyVersionId
                    where EF.Functions.Like(EF.Functions.Collate(f.Expression, MethodologyRegistryEdges.CaseInsensitiveCollation), "%DOCVALUE%")
                    select new { v.MethodologyId, Text = f.Expression })
                .ToListAsync(ct).ConfigureAwait(false)).Select(m => (m.MethodologyId, m.Text)));
            methodologyTexts.AddRange((await (
                    from v in db.MethodologyVersions.AsNoTracking()
                    where ids.Contains(v.MethodologyId) && v.Status == TemplateVersionStatus.Published && v.ScriptText != null
                          && EF.Functions.Like(EF.Functions.Collate(v.ScriptText, MethodologyRegistryEdges.CaseInsensitiveCollation), "%DOCVALUE%")
                    select new { v.MethodologyId, Text = v.ScriptText! })
                .ToListAsync(ct).ConfigureAwait(false)).Select(m => (m.MethodologyId, m.Text)));
        }

        var codesByVersion = versionIds.ToDictionary(
            v => v,
            v => templateFormulas.Where(f => f.TemplateVersionId == v).Select(f => f.Text)
                .Concat(methodologyIds.Where(m => m.TemplateVersionId == v)
                    .SelectMany(m => methodologyTexts.Where(t => t.MethodologyId == m.MethodologyId).Select(t => t.Text)))
                .SelectMany(text => Literal().Matches(text).Select(m => m.Groups["code"].Value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList());
        var allCodes = codesByVersion.Values.SelectMany(c => c).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (allCodes.Count == 0)
        {
            foreach (var owner in owners)
            {
                result[owner.PeriodKey] = (projectCode, []);
            }

            return result;
        }

        // Наявність документа шаблону-джерела в проєкті споживача за кожен рік — одним запитом (золотий проєкт — не джерело).
        var years = owners.Select(o => o.PeriodKey / 100).Distinct().ToList();
        var (first, last) = (years.Min() * 100, (years.Max() * 100) + 99);
        var present = (await (
                    from i in db.TableInstances.AsNoTracking()
                    where i.SheetCopyId == null && i.PeriodKeyValue >= first && i.PeriodKeyValue <= last
                    join doc in db.Documents.AsNoTracking() on i.DocumentId equals doc.Id
                    where doc.ProjectId == projectId
                    join project in db.Projects.AsNoTracking() on doc.ProjectId equals project.Id
                    where project.Code != Hse400CompositionMapping.GoldProjectCode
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

        foreach (var owner in owners)
        {
            var year = owner.PeriodKey / 100;
            result[owner.PeriodKey] = (
                projectCode,
                [.. codesByVersion[owner.VersionId].Where(code => !present.Contains((code.ToUpperInvariant(), year)))]);
        }

        return result;
    }

    /// <summary>Перший рядок <see cref="UnapprovedSourceMonth"/> «у проєкті немає джерела»; <c>null</c> — перешкоди немає.</summary>
    public static async Task<UnapprovedSourceMonth?> FirstMissingAsync(
        EcrDbContext db, long documentId, int periodKey, CancellationToken ct)
    {
        var (projectCode, missing) = await FindAsync(db, documentId, periodKey, ct).ConfigureAwait(false);
        return missing.Count == 0
            ? null
            : new UnapprovedSourceMonth(0, periodKey, projectCode, missing[0], SourceProjectMissing: true);
    }

    /// <summary>Рядки проблеми <see cref="ISourceIssueReader.SourceProjectMissing"/> за періоди (один на період і шаблон).</summary>
    public static async Task<IReadOnlyList<SourceIssueRow>> IssuesAsync(
        EcrDbContext db, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var found = await FindManyAsync(db, documentId, periodKeys, ct).ConfigureAwait(false);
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

    /// <summary>
    /// Версія документа за кожен період і проєкт — одним запитом через <c>doc.Period</c>; ключ, якого там немає, — окремим
    /// запитом (як <see cref="DocumentSourceMonthGate"/>: у продукті періоди документа завжди є в <c>doc.Period</c>).
    /// </summary>
    private static async Task<List<Owner>> OwnersAsync(EcrDbContext db, long documentId, List<int> keys, CancellationToken ct)
    {
        var found = await (
                from d in db.Documents.AsNoTracking()
                where d.Id == documentId
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                join per in db.Periods.AsNoTracking() on d.ProjectId equals per.ProjectId
                where keys.Contains(per.PeriodKeyValue)
                from pv in db.TemplateVersions.AsNoTracking()
                where pv.Id == (d.TemplateId == null
                    ? EcrDbContext.VersionOf(d.ProjectId, per.PeriodKeyValue)
                    : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, per.PeriodKeyValue))
                select new Owner(per.PeriodKeyValue, d.ProjectId, p.Code, pv.Id))
            .ToListAsync(ct).ConfigureAwait(false);

        foreach (var key in keys.Except(found.Select(o => o.PeriodKey)))
        {
            var periodKey = key;
            var single = await (
                    from d in db.Documents.AsNoTracking()
                    where d.Id == documentId
                    join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                    from pv in db.TemplateVersions.AsNoTracking()
                    where pv.Id == (d.TemplateId == null
                        ? EcrDbContext.VersionOf(d.ProjectId, periodKey)
                        : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, periodKey))
                    select new Owner(periodKey, d.ProjectId, p.Code, pv.Id))
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (single is not null)
            {
                found.Add(single);
            }
        }

        return found;
    }

    private sealed record Owner(int PeriodKey, int ProjectId, string ProjectCode, int VersionId);

    /// <summary>
    /// Літерал шаблону першого аргументу <c>DOCVALUE</c>: діалект шаблону й методології — одинарні лапки, скрипт — подвійні.
    /// </summary>
    [GeneratedRegex(@"DOCVALUE\s*\(\s*(?:'(?<code>[^']+)'|""(?<code>[^""]+)"")", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Literal();
}
