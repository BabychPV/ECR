// src/Ecr.Infrastructure/Persistence/SourceLinks.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Configuration;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ hse400-direct-ref P2 (DESIGN §3, AC-3/AC-7): джерело залежних документів — ШАБЛОН-джерело з його налаштуваннями (стан,
/// політика, перерахунок залежних), а не зв'язка B80. Споживачі (каскад, ворота, проблеми, нічний детектор…) ключуються
/// ребром (<see cref="EdgeKey"/>): кожна зв'язка окремо, як до P2, і пряме посилання шаблону.
/// </summary>
/// <remarks>
/// <para>
/// ⚠ До P4 зв'язка <c>cfg.DocumentSourceBinding</c>, якщо вона є для шаблону, лишається ДЖЕРЕЛОМ налаштувань (поведінка B80 без
/// змін, AC-7), а її перемикачі дзеркаляться в <c>cfg.Template</c> (<see cref="DocumentSourceBindingStore.SaveAsync"/>); шаблон
/// лише прямого посилання (<c>DOCVALUE</c>) бере налаштування з <c>cfg.Template</c> (дані — міграція P2) і читає документ завжди.
/// </para>
/// </remarks>
/// <param name="SourceTemplateId">Шаблон-джерело — ключ.</param>
/// <param name="TemplateCode">Код шаблону-джерела.</param>
/// <param name="State">Стан-ворота.</param>
/// <param name="Policy">Політика згоди на зміну джерела.</param>
/// <param name="RecalculateDependents">Ставити перерахунок залежних.</param>
/// <param name="ReadFromDocument">Споживачі читають документ (біт зв'язки; лише пряме посилання — завжди так).</param>
/// <param name="BindingId">Зв'язка B80 шаблону (до P4); <c>null</c> — лише пряме посилання.</param>
/// <param name="RegistryDefId">Довідник зв'язки; <c>null</c> — лише пряме посилання.</param>
/// <param name="BindingCode">Код зв'язки; <c>null</c> — лише пряме посилання.</param>
/// <param name="UpdatedAt">Остання зміна стану-воріт зв'язки, UTC; <c>null</c> — невідомо.</param>
/// <param name="StateBindingId">Зв'язка, під якою записано стан джерела в прогонах (пряме посилання шаблону зі зв'язкою).</param>
public sealed record SourceLink(
    int SourceTemplateId,
    string TemplateCode,
    DocumentSourceState State,
    DocumentSourcePolicy Policy,
    bool RecalculateDependents,
    bool ReadFromDocument,
    int? BindingId = null,
    int? RegistryDefId = null,
    string? BindingCode = null,
    DateTime? UpdatedAt = null,
    int? StateBindingId = null)
{
    /// <summary>Код для журналу й переліків: код зв'язки, без неї — код шаблону.</summary>
    public string Code => BindingCode ?? TemplateCode;

    /// <summary>Назва джерела в причині задачі: <c>source binding {зв'язка}</c> (як доти) або <c>source template {шаблон}</c>.</summary>
    public string Describe => BindingId is { } binding
        ? string.Create(CultureInfo.InvariantCulture, $"source binding {binding}")
        : string.Create(CultureInfo.InvariantCulture, $"source template {SourceTemplateId}");

    /// <summary>Ключ ребра графа (<see cref="Ecr.Application.DocumentDependencies.TemplateDependency.EdgeKey"/>).</summary>
    public int EdgeKey => BindingId ?? -SourceTemplateId;

    /// <summary>
    /// Префікс ключа записаного стану джерела в прогоні споживача (<c>CalculationRun.SourceStateJson</c>): id зв'язки, як доти
    /// (записані стани на live лишаються чинними), без зв'язки — <c>t{шаблон}</c>.
    /// </summary>
    public string StatePrefix => (BindingId ?? StateBindingId) is { } binding
        ? binding.ToString(CultureInfo.InvariantCulture)
        : string.Create(CultureInfo.InvariantCulture, $"t{SourceTemplateId}");

    /// <summary>Чи діє джерело для споживачів (з перекриттям біта читання для тестів).</summary>
    /// <param name="readOverride">Перекриття біта <see cref="ReadFromDocument"/>; <c>null</c> — біт.</param>
    public bool Reads(bool? readOverride) => readOverride ?? ReadFromDocument;

    /// <summary>Ціль злитої задачі впливу джерела (<see cref="RegistryImpactRecalculationTarget"/>).</summary>
    /// <param name="year">Рік.</param>
    /// <param name="month">Місяць; <c>null</c> — увесь рік.</param>
    /// <param name="includeApproved">Перекриття адміністратора «й затверджені».</param>
    /// <param name="sourceProjectId">Проєкт документа-джерела; <c>null</c> — усі проєкти.</param>
    public string Target(int year, int? month, bool includeApproved = false, int? sourceProjectId = null)
        => BindingId is { } binding
            ? RegistryImpactRecalculationTarget.ForSourceChange(binding, year, month, includeApproved)
            : RegistryImpactRecalculationTarget.ForDirectSourceChange(SourceTemplateId, year, month, sourceProjectId, includeApproved);

    /// <summary>Завдання задачі впливу джерела.</summary>
    /// <param name="reason">Причина (журнал задач).</param>
    /// <param name="year">Рік.</param>
    /// <param name="month">Місяць; <c>null</c> — увесь рік.</param>
    /// <param name="hop">Ланка ланцюжка джерел.</param>
    /// <param name="sourceProjectId">Проєкт документа-джерела; <c>null</c> — усі проєкти.</param>
    /// <param name="approvedOverride">Перекриття адміністратора «й затверджені».</param>
    public RegistryImpactRecalculationRequest Request(
        string reason, int year, int? month, int hop = 0, int? sourceProjectId = null, ApprovedRecalculationOverride? approvedOverride = null)
        => new(
            RegistryDefId ?? 0,
            [],
            reason,
            year,
            BindingId,
            month,
            hop,
            IncludeApproved: approvedOverride is not null,
            OverrideUserId: approvedOverride?.UserId,
            OverrideReason: approvedOverride?.Reason,
            SourceTemplateId: SourceTemplateId,
            SourceProjectId: BindingId is null ? sourceProjectId : null);
}

/// <summary>✎ hse400-direct-ref P2: читання джерел (<see cref="SourceLink"/>) — одне місце правила «зв'язка, інакше шаблон».</summary>
public static class SourceLinks
{
    /// <summary>
    /// Усі джерела ОДНИМ запитом і без графа: шаблони зі зв'язкою B80, шаблони ребер виду 6 і шаблони, які <c>DOCVALUE</c>
    /// взагалі може читати (один документ на проєкт і таблиця-потік — те саме правило, що перевірка публікації, AC-20).
    /// </summary>
    /// <remarks>
    /// ⛔ Гарячі шляхи (хук правки, затвердження, проблеми, оцінка впливу) питають джерела раніше за будь-який вихід: граф тут
    /// будувався б для кожного документа, зокрема не-джерела. Споживачів однаково називає граф — шаблон без споживачів нікого
    /// не будить.
    /// </remarks>
    /// <param name="db">Контекст.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="directTemplateIds">Шаблони прямих ребер графа, відомі викликачу; <c>null</c> — лише за правилом вище.</param>
    /// <returns>За шаблоном і зв'язкою; пряме посилання шаблону — останнім.</returns>
    public static async Task<List<SourceLink>> LoadAsync(
        EcrDbContext db, CancellationToken ct, IReadOnlyCollection<int>? directTemplateIds = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        var streams = Hse400CompositionMapping.Streams.ToList();
        var known = directTemplateIds?.ToList() ?? [];
        var rows = await (
                from t in db.Templates.AsNoTracking()
                select new
                {
                    t.Id, t.Code, t.SourceState, t.SourcePolicy, t.SourceRecalculateDependents,
                    Direct = known.Contains(t.Id)
                             || db.FormulaDependencies.Any(d => d.SourceTemplateId == t.Id)
                             || (t.SingleDocumentPerProject
                                 && (from v in db.TemplateVersions
                                     where v.TemplateId == t.Id
                                     join s in db.SheetDefs on v.Id equals s.TemplateVersionId
                                     where !s.IsDeleted
                                     join d in db.TableDefs on s.Id equals d.SheetDefId
                                     where !d.IsDeleted && streams.Contains(d.Code)
                                     select d.Id).Any()),
                }
                into t
                join b in db.DocumentSourceBindings.AsNoTracking() on t.Id equals b.SourceTemplateId into bs
                from b in bs.DefaultIfEmpty()
                where t.Direct || b != null
                orderby t.Id, b.Id
                select new { Template = t, Binding = b })
            .ToListAsync(ct).ConfigureAwait(false);

        var links = new List<SourceLink>();
        foreach (var group in rows.GroupBy(r => r.Template.Id).OrderBy(g => g.Key))
        {
            var t = group.First().Template;
            var bindings = group.Where(r => r.Binding is not null).Select(r => r.Binding!).OrderBy(b => b.Id).ToList();
            links.AddRange(bindings.Select(b => new SourceLink(
                t.Id, t.Code, b.SourceState, b.Policy, b.RecalculateDependents, b.ReadFromDocument, b.Id, b.RegistryDefId, b.Code,
                b.UpdatedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null)));
            if (t.Direct)
            {
                // До P4 налаштування джерела — перша зв'язка шаблону (її перемикачі дзеркаляться в cfg.Template); читання — завжди.
                var first = bindings.Count > 0 ? bindings[0] : null;
                links.Add(new SourceLink(
                    t.Id, t.Code, first?.SourceState ?? t.SourceState, first?.Policy ?? t.SourcePolicy,
                    first?.RecalculateDependents ?? t.SourceRecalculateDependents, ReadFromDocument: true, StateBindingId: first?.Id));
            }
        }

        return links;
    }

    /// <summary>
    /// Таблиці джерела: таблиці шаблону-джерела (усі версії), чий код — потік складу HSE400 (те саме відображення, що в
    /// читачі документа й завантажувачі складу).
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="sourceTemplateId">Шаблон-джерело.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<List<int>> TableIdsAsync(EcrDbContext db, int sourceTemplateId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var tables = await (
                from v in db.TemplateVersions.AsNoTracking()
                where v.TemplateId == sourceTemplateId
                join s in db.SheetDefs.AsNoTracking() on v.Id equals s.TemplateVersionId
                where !s.IsDeleted
                join d in db.TableDefs.AsNoTracking() on s.Id equals d.SheetDefId
                where !d.IsDeleted
                select new { d.Id, d.Code })
            .ToListAsync(ct).ConfigureAwait(false);

        return [.. tables
            .Where(t => Hse400CompositionMapping.Streams.Any(s => string.Equals(s, t.Code, StringComparison.OrdinalIgnoreCase)))
            .Select(t => t.Id)];
    }
}
