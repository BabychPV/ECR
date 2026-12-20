// src/Ecr.Infrastructure/Persistence/MethodologyReadFieldsBackfill.cs
using Ecr.Application.Calculations.Scripting;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ D-568: одноразовий дозапис <c>calc.MethodologyReadField</c> для версій-скриптів, опублікованих до D-568 (у них переліку
/// немає): скрипт компілюється, і поля власної таблиці записуються тим самим правилом, що й при публікації
/// (<see cref="ScriptReadFields"/>).
/// </summary>
/// <remarks>
/// <para>
/// Виконує застосунок на старті після сіду (як <see cref="MethodologyArgumentsBackfill"/>). Ідемпотентний і самообмежений:
/// береться лише опублікована/застаріла версія з рушієм <c>Script</c> без жодного рядка; після першого проходу таких немає.
/// </para>
/// <para>
/// ⛔ Безпечний бік: скрипт, що не компілюється, отримує рядок <see cref="MethodologyReadField.AllFields"/> («читає будь-що»);
/// версія, до якої дозапис не дійшов (збій старту, стеля), лишається без рядків — прохід читача вважає її читачем усього,
/// доки її не дозапишуть чи не перевидадуть. Пропущеного читача немає в жодному разі.
/// </para>
/// </remarks>
/// <param name="db">Контекст бази.</param>
/// <param name="logger">Журнал старту; <c>null</c> — без журналу.</param>
public sealed partial class MethodologyReadFieldsBackfill(EcrDbContext db, ILogger? logger = null)
{
    /// <summary>Стеля версій за один старт (скриптів у базі — десятки).</summary>
    private const int MaxVersions = 5_000;

    /// <summary>Лише тести: обмежити дозапис цими версіями (спільна тестова база).</summary>
    internal IReadOnlyCollection<int>? OnlyVersions { get; init; }

    /// <summary>Лише тести: викликається перед компіляцією кожної версії (кинути — збій компіляції чи рефлексії).</summary>
    internal Action<int>? BeforeCompileProbe { get; init; }

    /// <summary>Лише тести: викликається перед збереженням (вставити ті самі рядки — гонка двох екземплярів).</summary>
    internal Func<CancellationToken, Task>? BeforeSaveProbe { get; init; }

    /// <summary>Виконує дозапис. Не кидає (крім скасування): збій — попередження в журнал, старт іде далі.</summary>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки версій дозаписано (0 — і при збої).</returns>
    /// <remarks>
    /// ⛔ Огляд b9, п. 2: контекст — спільний scoped контекст старту. Збій збереження (гонка двох екземплярів на
    /// <c>UQ_MethodologyReadField</c>, обрив з'єднання) лишав додані рядки відстежуваними — наступний <c>SaveChanges</c> старту
    /// повторив би їх і впав. Тож при збої додані цим дозаписом рядки знімаються з відстеження. Версія без запису лишається
    /// «читачем усього» (безпечний бік) і дозапишеться наступним стартом.
    /// </remarks>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        try
        {
            return await RunCoreAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var entry in db.ChangeTracker.Entries<MethodologyReadField>().Where(e => e.State == EntityState.Added).ToList())
            {
                entry.State = EntityState.Detached;
            }

            if (logger is not null)
            {
                LogFailed(logger, ex.GetType().Name, ex.Message);
            }

            return 0;
        }
    }

    private async Task<int> RunCoreAsync(CancellationToken ct)
    {
        var query = db.MethodologyVersions.AsNoTracking();
        if (OnlyVersions is { } only)
        {
            query = query.Where(v => only.Contains(v.Id));
        }

        // ✎ integ-ms-script-rules: і версії, чий перелік записано до ознаки «читається не на кожному шляху» (IsConditional
        // null у рядку поля) — перелік переписується тим самим правилом; доти вимога за таким полем лише попереджає.
        var versions = await query
            .Where(v => v.Engine == MethodologyEngine.Script
                        && (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated)
                        && (!db.MethodologyReadFields.Any(f => f.MethodologyVersionId == v.Id)
                            || (v.ScriptText != null && v.ScriptText != ""
                                && db.MethodologyReadFields.Any(f => f.MethodologyVersionId == v.Id
                                                                 && (f.IsConditional == null || (f.IsConditional == true && f.Guard == null))
                                                                 && f.FieldCode != MethodologyReadField.RecordedMarker
                                                                 && f.FieldCode != MethodologyReadField.AllFields))))
            .OrderBy(v => v.Id)
            .Select(v => new
            {
                v.Id,
                v.ScriptText,
                v.NumericMode,
                Library = db.Methodologies.Any(m => m.Id == v.MethodologyId && m.Kind == MethodologyKind.Library),
            })
            .Take(MaxVersions)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (versions.Count == 0)
        {
            return 0;
        }

        var unknown = 0;
        foreach (var version in versions)
        {
            // ✎ Огляд b9, п. 2: збій компіляції чи обходу дерева (виняток, не лише «не скомпілювалось») — та сама відповідь
            // «читає будь-що» для ЦІЄЇ версії, решта дозаписується як завжди.
            IReadOnlyList<ScriptReadField>? fields;
            try
            {
                BeforeCompileProbe?.Invoke(version.Id);
                var compiled = Ecr.Scripting.ScriptCompiler
                    .Compile(version.ScriptText ?? string.Empty, new Ecr.Scripting.ScriptCompileOptions(version.NumericMode, version.Library))
                    .Script;
                fields = compiled is null
                    ? null
                    : ScriptReadFields.Of(
                        compiled,
                        Ecr.Scripting.ScriptBranchGuards.Of(compiled, await EntryIdsAsync(compiled, ct).ConfigureAwait(false)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                fields = null;
            }

            var stale = await db.MethodologyReadFields
                .Where(f => f.MethodologyVersionId == version.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (stale.Count > 0)
            {
                // Перелік до ознаки IsConditional: скомпільовано — переписується; ні — поля лишаються, позначені «не на кожному
                // шляху» (вимога за ними попереджає, як і за null), щоб версію не вибирало знову на кожному старті.
                // Версію без тексту скрипта запит не вибирає зовсім: виводити нема з чого, перелік лишається як записали.
                if (fields is null)
                {
                    foreach (var field in stale.Where(f => f.IsConditional is null || (f.IsConditional == true && f.Guard is null)))
                    {
                        field.WithConditional(true).WithGuard(Ecr.Scripting.ScriptBranchGuards.Unrecognized);
                    }

                    continue;
                }

                db.MethodologyReadFields.RemoveRange(stale);
            }

            db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false)
                .WithGuard(fields?.FirstOrDefault(f => f.FieldCode.Length == 0)?.Guard));
            if (fields is null)
            {
                unknown++;
                db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.AllFields, otherMonths: true));
                continue;
            }

            foreach (var field in fields
                         .Where(f => f.FieldCode.Length is > 0 and <= MethodologyReadField.MaxFieldCodeLength))
            {
                db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, field.FieldCode, field.OtherMonths)
                    .WithConditional(field.IsConditional)
                    .WithGuard(field.Guard));
            }
        }

        if (BeforeSaveProbe is not null)
        {
            await BeforeSaveProbe(ct).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (logger is not null)
        {
            LogBackfilled(logger, versions.Count, unknown);
        }

        return versions.Count;
    }

    /// <summary>
    /// ✎ integ-ms-script-rules: Id записів <c>entry()</c> скрипта (для умов гілок) — одним запитом на всі записи версії; код без
    /// регістру, як <c>ScriptRuntime.EntryKey</c>.
    /// </summary>
    private readonly Dictionary<string, int?> definitionsByCode = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, Dictionary<string, long>> entriesByDefinition = [];

    private async Task<Func<string, string, long?>> EntryIdsAsync(Ecr.Scripting.CompiledScript script, CancellationToken ct)
    {
        if (script.RegistryEntries.Count == 0)
        {
            return static (_, _) => null;
        }

        // Записи довідника — раз на прогін дозапису (кеш за довідником), не на кожну версію.
        var found = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var registry in script.RegistryEntries.Select(e => e.RegistryCode).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!definitionsByCode.TryGetValue(registry, out var definitionId))
            {
                definitionsByCode[registry] = definitionId = await db.RegistryDefs.AsNoTracking()
                    .Where(d => d.Code == registry)
                    .Select(d => (int?)d.Id)
                    .FirstOrDefaultAsync(ct)
                    .ConfigureAwait(false);
            }

            if (definitionId is not { } defId)
            {
                continue;
            }

            // ✎ L-огляд #1315: видалених записів НЕ відкидаємо — як FindEntryByCodeAsync, яким Id беруть публікація
            // (ScriptMaterializer) і рантайм entry() (ScriptCalculationModule); інакше умова розійшлася б зі скриптом.
            if (!entriesByDefinition.TryGetValue(defId, out var codes))
            {
                entriesByDefinition[defId] = codes = (await db.RegistryEntries.AsNoTracking()
                        .Where(e => e.RegistryDefId == defId)
                        .Select(e => new { e.Id, Code = e.Code.ToString() })
                        .ToListAsync(ct)
                        .ConfigureAwait(false))
                    .GroupBy(e => e.Code, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
            }

            foreach (var (code, id) in codes)
            {
                found.TryAdd(registry + "\u0001" + code, id);
            }
        }

        return (registry, code) => found.TryGetValue(registry + "\u0001" + code, out var id) ? id : null;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "D-568: script read fields backfilled for {Versions} published versions; not compiled (readers of everything) {Unknown}.")]
    private static partial void LogBackfilled(ILogger logger, int versions, int unknown);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "D-568: script read fields backfill failed ({Kind}: {Error}) - versions without a record remain readers of everything, the next startup retries.")]
    private static partial void LogFailed(ILogger logger, string kind, string error);
}
