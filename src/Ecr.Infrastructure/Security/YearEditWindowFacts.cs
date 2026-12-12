using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Security;

/// <summary>
/// ✎ b14 (D-579, огляд H-2): <see cref="IYearEditWindowFacts"/> — один запит (документ × проєкт × прапорець шаблону) і
/// чисте правило <see cref="Domain.Services.YearEditWindowRule"/>. Ті самі факти бере правка й перерахунок.
/// </summary>
/// <param name="db">Контекст.</param>
/// <param name="clock">Годинник (момент рішення).</param>
/// <param name="windowDefaults">✎ project-window: системне типове зміщення; <c>null</c> (тести) — 45.</param>
public sealed class YearEditWindowFacts(EcrDbContext db, IClock clock, IProjectWindowDefaults? windowDefaults = null)
    : IYearEditWindowFacts
{
    /// <inheritdoc />
    public async Task<PeriodState?> StateAsync(long documentId, int year, CancellationToken ct)
        => await StateAsync(
                db, documentId, year, clock.UtcNow,
                await ProjectWindowResolution.SystemOffsetDaysAsync(windowDefaults, ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);

    /// <summary>Те саме для викликачів зі своїм контекстом і моментом (служба доступу, задача перерахунку).</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="year">Рік екземпляра.</param>
    /// <param name="nowUtc">Момент рішення.</param>
    /// <param name="systemDefaultOffsetDays">✎ project-window: системне типове зміщення (прочитане викликачем раз на прогін).</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<PeriodState?> StateAsync(
        EcrDbContext db, long documentId, int year, DateTime nowUtc, int systemDefaultOffsetDays, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);

        // Шаблон документа; без TemplateId — шаблон версії ПЕРІОДУ-якоря (doc.fn_VersionOf), не «чинна» версія проєкту.
        var anchorKey = (year * 100) + 1;
        var facts = await (
                from d in db.Documents.AsNoTracking()
                where d.Id == documentId
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                select new
                {
                    p.Status,
                    p.PeriodKind,
                    p.WindowOffsetDays,
                    p.TimeZoneId,
                    // ✎ project-window (етап 2): правило шаблону в проєкті (doc.ProjectTemplate.RuleKind) замість прапорця
                    // шаблону; той самий шаблон, що доти (власний або версії періоду-якоря).
                    Rule = db.ProjectTemplates
                        .Where(pt => pt.ProjectId == d.ProjectId
                                     && ((d.TemplateId != null && pt.TemplateId == d.TemplateId)
                                         || db.TemplateVersions.Any(v => v.TemplateId == pt.TemplateId
                                             && v.Id == (d.TemplateId == null
                                                 ? EcrDbContext.VersionOf(d.ProjectId, anchorKey)
                                                 : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, anchorKey)))))
                        .Select(pt => new { pt.RuleKind, pt.WindowOffsetDays })
                        .FirstOrDefault(),
                    // ✎ project-window (етап 2, рішення координатора B): рядка doc.ProjectTemplate немає — прапорець шаблону, як на main
                    // (та сама умова шаблону, що доти); типове правило — ProjectTemplate.DefaultRuleKind (місячність перевіряє Decide).
                    YearWindowFlag = db.Templates.Any(t => t.YearEditWindow
                        && db.TemplateVersions.Any(v => v.TemplateId == t.Id
                            && v.Id == (d.TemplateId == null
                                ? EcrDbContext.VersionOf(d.ProjectId, anchorKey)
                                : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, anchorKey)))),
                })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return facts is null
            ? null
            : Decide(
                facts.Rule?.RuleKind ?? ProjectTemplate.DefaultRuleKind(facts.YearWindowFlag, facts.PeriodKind), facts.Status, facts.PeriodKind, facts.WindowOffsetDays,
                systemDefaultOffsetDays, facts.TimeZoneId, year, nowUtc, facts.Rule?.WindowOffsetDays);
    }

    /// <summary>
    /// Спільне рішення (правка — тим самим запитом проєкту, перерахунок — через <see cref="StateAsync(EcrDbContext, long, int, DateTime, int, CancellationToken)"/>).
    /// </summary>
    /// <param name="rule">
    /// ✎ project-window (етап 2): правило шаблону документа в проєкті (<c>doc.ProjectTemplate.RuleKind</c>); річні дані
    /// окремо задають <see cref="ProjectTemplateRuleKind.WholeWindowYearData"/> (колишній прапорець
    /// <c>cfg.Template.YearEditWindow</c>) і <see cref="ProjectTemplateRuleKind.WholeWindowAll"/>.
    /// </param>
    /// <param name="status">Стан проєкту.</param>
    /// <param name="kind">Вид періодів проєкту.</param>
    /// <param name="windowOffsetDays">Власне зміщення вікна проєкту; <c>null</c> — «як у системі».</param>
    /// <param name="systemDefaultOffsetDays">Системне типове зміщення.</param>
    /// <param name="timeZoneId">Пояс майданчика.</param>
    /// <param name="year">Рік екземпляра.</param>
    /// <param name="nowUtc">Момент рішення.</param>
    /// <param name="templateOffsetDays">Зміщення вікна шаблону (лише звужує); <c>null</c> — «як у проєкті».</param>
    /// <returns>Стан вікна; <c>null</c> — вікно не діє (агрегат місяців, як доти).</returns>
    public static PeriodState? Decide(
        ProjectTemplateRuleKind rule,
        ProjectStatus status,
        PeriodKind kind,
        int? windowOffsetDays,
        int systemDefaultOffsetDays,
        string timeZoneId,
        int year,
        DateTime nowUtc,
        int? templateOffsetDays = null)
        // ⚠ Як стани місяців: за датою — лише активний місячний проєкт; чернетка лишається на збереженому агрегаті.
        // ⚠ Рік ЕКЗЕМПЛЯРА (огляд L-5), а не межі проєкту: вікно — 01.01…31.12 цього року + чинне зміщення проєкту.
        // Так рахував прапорець YearEditWindow, і перенесені PW01 шаблони (RuleKind = 2) мусять поводитися побайтно так
        // само. План (§5.2 п. 2) переводить відлік на Project.PeriodEnd — окремим кроком: для помісячних проєктів,
        // створених обробником, PeriodEnd і є 31.12 року, тож різниця — лише в багаторічних чи нестандартних межах.
        => kind == PeriodKind.Monthly && status == ProjectStatus.Active
            ? TemplatePeriodRule.YearLevelData(
                rule,
                ProjectWindowResolver.Instance.ResolveTemplate(
                    new ProjectWindowFacts(new DateOnly(year, 1, 1), new DateOnly(year, 12, 31), windowOffsetDays, timeZoneId),
                    systemDefaultOffsetDays,
                    templateOffsetDays).Grace,
                nowUtc)
            : null;
}
