// src/Ecr.Infrastructure/Persistence/MethodologyRegistryUseBackfill.cs
using System.Text.Json;
using Ecr.Application.Calculations.Scripting;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ fx-calc-subject-recalc-triggers (AC-1): дозапис ребер <c>cfg.RegistryUse</c> для опублікованих версій-скриптів, яким їх не
/// записали (провізія поза обробником публікації, до AC-1): скрипт компілюється, ребра — тим самим правилом, що й при публікації
/// (<see cref="ScriptMaterializer.RegistryUseSource"/>, довідники з <c>REG*</c> скрипта).
/// </summary>
/// <remarks>
/// <para>
/// Виконує застосунок на старті (як <see cref="MethodologyReadFieldsBackfill"/>). Ідемпотентний: береться лише опублікована/
/// застаріла версія з рушієм <c>Script</c> без ЖОДНОГО ребра «версія → довідник»; після першого проходу таких, що читають відомі
/// довідники, немає, тож другий старт нічого не змінює (upgrade ×2 = 0 змін). Версія, чий скрипт довідників не читає чи не
/// компілюється, лишається без ребер — і на наступному старті знову нічого не дає.
/// </para>
/// <para>
/// ⚠ Не кидає (крім скасування): збій — попередження в журнал, додані рядки знімаються з відстеження спільного контексту старту.
/// Штамп складу розрахунків-суб'єктів від ребер не залежить цілком: він ще й виводить довідники зі скрипта сам.
/// </para>
/// <para>
/// fx-methodology-substance-registry-use: the second step adds the implicit uses (<see cref="MethodologyImplicitRegistryUses"/>) of
/// published and deprecated versions with one <c>INSERT … SELECT … WHERE NOT EXISTS</c>: a second start inserts nothing. Results older
/// than the last change of such a registry become out of date; the step itself queues nothing.
/// </para>
/// </remarks>
/// <param name="db">Контекст бази.</param>
/// <param name="logger">Журнал старту; <c>null</c> — без журналу.</param>
public sealed partial class MethodologyRegistryUseBackfill(EcrDbContext db, ILogger? logger = null)
{
    /// <summary>Стеля версій за один старт.</summary>
    private const int MaxVersions = 5_000;

    /// <summary>Лише тести: обмежити дозапис цими версіями (спільна тестова база).</summary>
    internal IReadOnlyCollection<int>? OnlyVersions { get; init; }

    /// <summary>Виконує дозапис.</summary>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки ребер додано (0 — і при збої).</returns>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        try
        {
            return await RunCoreAsync(ct).ConfigureAwait(false) + await RunImplicitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var entry in db.ChangeTracker.Entries<RegistryUse>().Where(e => e.State == EntityState.Added).ToList())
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

        var versions = await query
            .Where(v => v.Engine == MethodologyEngine.Script
                        && v.ScriptText != null

                        // ✎ огляд #1111 LOW-3: скрипт без жодного REG* не компілювати на кожному старті (ребер у нього не буде).
                        && v.ScriptText.Contains("REG")
                        && (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated)
                        && !db.RegistryUses.Any(u => u.SourceKind == RegistryUse.MethodologyVersionSource && u.SourceId == v.Id
                                                     && u.FormulaCode != MethodologyImplicitRegistryUses.Substances
                                                     && u.FormulaCode != MethodologyImplicitRegistryUses.RowFilter))
            .OrderBy(v => v.Id)
            .Select(v => new
            {
                v.Id,
                v.ScriptText,
                v.NumericMode,
                v.Level,
                Library = db.Methodologies.Any(m => m.Id == v.MethodologyId && m.Kind == MethodologyKind.Library),
            })
            .Take(MaxVersions)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (versions.Count == 0)
        {
            return 0;
        }

        var codesByVersion = new Dictionary<int, IReadOnlyList<string>>();
        foreach (var version in versions)
        {
            var compiled = Ecr.Scripting.ScriptCompiler.Compile(
                    version.ScriptText!,
                    new Ecr.Scripting.ScriptCompileOptions(
                        version.NumericMode, version.Library, IsModuleLevel: version.Level == CalculationLevel.Module))
                .Script;
            if (compiled is { RegistryCodes.Count: > 0 })
            {
                codesByVersion[version.Id] = [.. compiled.RegistryCodes.Distinct(StringComparer.OrdinalIgnoreCase)];
            }
        }

        var wanted = codesByVersion.Values.SelectMany(c => c).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (wanted.Count == 0)
        {
            return 0;
        }

        var registries = (await db.RegistryDefs.AsNoTracking()
                .Where(d => wanted.Contains(d.Code))
                .Select(d => new { d.Id, d.Code })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .GroupBy(d => d.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Min(d => d.Id), StringComparer.OrdinalIgnoreCase);

        var added = 0;
        foreach (var (versionId, codes) in codesByVersion.OrderBy(v => v.Key))
        {
            foreach (var registryId in codes.Where(registries.ContainsKey).Select(c => registries[c]).Distinct().Order())
            {
                db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(versionId, ScriptMaterializer.RegistryUseSource, registryId, fieldPath: null));
                added++;
            }
        }

        if (added == 0)
        {
            return 0;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (logger is not null)
        {
            LogBackfilled(logger, added, codesByVersion.Count);
        }

        return added;
    }

    /// <summary>Implicit uses of published versions, set-based and idempotent.</summary>
    private async Task<int> RunImplicitAsync(CancellationToken ct)
    {
        var only = OnlyVersions is { } versions ? JsonSerializer.Serialize(versions) : null;
        var added = await db.Database
            .ExecuteSqlRawAsync(
                $$"""
                INSERT INTO cfg.RegistryUse (SourceKind, SourceId, FormulaCode, RegistryDefId, FieldPath)
                SELECT 1, i.MethodologyVersionId, i.Source, i.RegistryDefId, NULL
                  FROM {{MethodologyImplicitRegistryUses.PublishedVersionsSql}}
                  JOIN calc.MethodologyVersion AS v ON v.Id = i.MethodologyVersionId
                 WHERE v.Status IN ({{(byte)TemplateVersionStatus.Published}}, {{(byte)TemplateVersionStatus.Deprecated}})
                   AND ({0} IS NULL OR v.Id IN (SELECT CAST(j.value AS int) FROM OPENJSON({0}) AS j))
                   AND NOT EXISTS (SELECT 1
                                     FROM cfg.RegistryUse AS u WITH (UPDLOCK, HOLDLOCK)
                                    WHERE u.SourceKind = 1
                                      AND u.SourceId = i.MethodologyVersionId
                                      AND u.FormulaCode = i.Source
                                      AND u.RegistryDefId = i.RegistryDefId)
                """,
                [new Microsoft.Data.SqlClient.SqlParameter("@only", System.Data.SqlDbType.NVarChar, -1) { Value = (object?)only ?? DBNull.Value }],
                ct)
            .ConfigureAwait(false);
        if (added > 0 && logger is not null)
        {
            LogImplicitBackfilled(logger, added);
        }

        return added;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Backfilled {Uses} implicit registry uses (substances, row filter) of published methodology versions (cfg.RegistryUse).")]
    private static partial void LogImplicitBackfilled(ILogger logger, int uses);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "AC-1: backfilled {Uses} 'script version -> registry' edges (cfg.RegistryUse) for {Versions} published versions.")]
    private static partial void LogBackfilled(ILogger logger, int uses, int versions);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "AC-1: script registry edges backfill failed ({Kind}: {Error}) - the next startup retries.")]
    private static partial void LogFailed(ILogger logger, string kind, string error);
}
