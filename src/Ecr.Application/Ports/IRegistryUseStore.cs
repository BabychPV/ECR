// src/Ecr.Application/Ports/IRegistryUseStore.cs
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Ports;

/// <summary>
/// Ребра <c>cfg.RegistryUse</c> формул версії методології (<c>SourceKind = 1</c>, RT-23b,
/// FEATURE-REGISTRY-TABLES §5.8–5.9): які довідники й поля читає кожна формула.
/// </summary>
/// <remarks>
/// ⛔ Ребра — похідні дані публікації: публікація версії переписує їх ЦІЛКОМ. Змінена
/// формула, що більше не читає довідник, не має лишати застарілого ребра — інакше
/// «Де використано» (RT-19) і свіжість результатів (RT-25) показували б залежність,
/// якої у виразах уже немає.
///
/// ⚠ Правила довідника (<c>SourceKind = 2</c>) переписує <see cref="IRegistryStore.ReplaceRuleUsesAsync"/>;
/// <c>SourceKind = 0</c> is replaced by <see cref="ReplaceTemplateUsesAsync"/>.
/// </remarks>
public interface IRegistryUseStore
{
    /// <summary>
    /// Переписує ребра версії методології: усі ребра <c>SourceKind = 1</c> з
    /// <c>SourceId = <paramref name="methodologyVersionId"/></c> прибираються,
    /// <paramref name="uses"/> ставляться в чергу вставки.
    /// </summary>
    /// <param name="methodologyVersionId">Версія, що публікується.</param>
    /// <param name="uses">
    /// Нові ребра — лише <see cref="RegistryUse.ForMethodologyFormula"/> цієї версії;
    /// порожньо — версія довідників не читає.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Задача заміни; збереження робить <c>IUnitOfWork</c> публікації.</returns>
    /// <remarks>
    /// ⚠ Зберігає викликач тим самим <c>SaveChanges</c>, що й публікацію версії: видалення
    /// й вставка лягають разом із нею, тож проміжного стану «ребер немає» ніхто не бачить.
    /// <para>
    /// fx-methodology-substance-registry-use: <paramref name="uses"/> are the uses NAMED in the text. The store adds the implicit ones
    /// itself (substances, entries of constants, row activity filter), so no publication path can forget them.
    /// </para>
    /// </remarks>
    public Task ReplaceMethodologyUsesAsync(
        int methodologyVersionId, IReadOnlyCollection<RegistryUse> uses, CancellationToken ct);

    /// <summary>
    /// Replaces the row activity filter uses of all published versions of a methodology: the filter belongs to the methodology and
    /// changes without a publication. The caller saves, together with the filter itself.
    /// </summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="registryCode">Registry of the new filter; <c>null</c> - the filter is removed.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Completed when the replacement is staged.</returns>
    public Task ReplaceRowFilterUsesAsync(int methodologyId, string? registryCode, CancellationToken ct);

    /// <summary>
    /// fx-registry-use-complete: a new version of a library is used by the published versions that import it (also through another
    /// library), although they are not published again. Adds the missing uses to them; the caller saves.
    /// </summary>
    /// <param name="libraryMethodologyId">Library.</param>
    /// <param name="registryDefIds">Registries its new version reads.</param>
    /// <param name="readsCallerEntries">The library reads an entry the caller gives it: possible is every registry the caller's run loads -
    /// its lookup columns, its recorded registries and all that these refer to.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Only adds: an earlier library version stays in effect for earlier months. A month of an importer becomes out of date only if such a
    /// registry changed after its run - by the usual rule of the staleness queries.
    /// </remarks>
    /// <returns>Completed when the new uses are staged.</returns>
    public Task AddImporterUsesAsync(
        int libraryMethodologyId, IReadOnlyCollection<int> registryDefIds, bool readsCallerEntries, CancellationToken ct);

    /// <summary>
    /// fx-registry-use-complete: replaces the uses of the formulas of a template version (<c>SourceKind = 0</c>). The caller saves, together
    /// with the publication of the version.
    /// </summary>
    /// <param name="templateVersionId">Version that is published.</param>
    /// <param name="uses">New uses, only <see cref="RegistryUse.ForTemplateFormula"/>; empty - the formulas read no registry.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Completed when the replacement is staged.</returns>
    public Task ReplaceTemplateUsesAsync(int templateVersionId, IReadOnlyCollection<RegistryUse> uses, CancellationToken ct);
}
