// src/Ecr.Application/Documents/GetCalculationStepsHandler.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// ✎ D-565 (PERF-03): кроки розрахунку ОДНОГО рядка в актуальному прогоні — «який крок упав і з якими входами» для
/// проблеми рядка <c>StepError</c>.
/// </summary>
/// <remarks>
/// ⚠ Мінімальне читання для діагностики, а не екран «Чому це число?» (FEATURE-HSE301-VIEW §10.3): кроки рядка за адресою
/// (документ, період, екземпляр таблиці, ключ рядка) — та сама адреса, якою користуватиметься той екран.
/// <para>
/// ⛔ Чесність: кроків немає, бо прогін їх не записав (трасування методології було вимкнено), — це ФАКТ прогону у відповіді
/// (<see cref="CalculationStepsDto.NotRecordedMethodologyIds"/>), а не порожній перелік, що читався б як «помилок немає».
/// </para>
/// <para>
/// ⚠ Право — <c>Calculation.View</c> і видимість документа (невидимий — 404, B-08); таблиця, схована від читача, — 404,
/// як і неіснуюча. Читачу з обмеженнями по аркушах значення входів-аргументів не віддаються (лише коди): вхід може
/// бути коміркою схованої колонки, а адреси колонки в кроці немає, щоб це перевірити.
/// </para>
/// </remarks>
public sealed class GetCalculationStepsHandler(
    ICalculationTraceReader traces,
    ICalculationResultStore results,
    IRowStore rows,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IRegistryStore? registries = null,
    IMetadataCache? metadata = null,
    IMonthColumnRouter? monthRouter = null)
{
    /// <summary>Право на читання результатів розрахунку (`02-contracts.md` §9).</summary>
    public const string Permission = "Calculation.View";

    /// <summary>Стеля кроків одного рядка у відповіді.</summary>
    public const int MaxSteps = 200;

    /// <summary>Віддає кроки рядка в актуальному прогоні.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці рядка.</param>
    /// <param name="rowKey">Ключ рядка.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Кроки й факт прогону; без актуального прогону — <c>RunId = null</c> і порожньо.</returns>
    /// <exception cref="NotFoundException">Документ невидимий, екземпляр чужий чи схований.</exception>
    public async Task<CalculationStepsDto> HandleAsync(
        long documentId, int periodKey, long tableInstanceId, string rowKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rowKey);

        var profile = await PermissionCheck.RequireInAnyProjectAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, Permission, ct).ConfigureAwait(false);

        var instance = await rows.ResolveTableInstanceAsync(tableInstanceId, ct).ConfigureAwait(false);
        if (instance.DocumentId != documentId)
        {
            throw TableNotFound(documentId, tableInstanceId);
        }

        var scope = await DocumentSheetVisibility.RestrictingScopeAsync(access, profile, documentId, periodKey, ct, values: true)
            .ConfigureAwait(false);
        if (scope is not null && !scope.CanReadTable(instance.TableDefId))
        {
            throw TableNotFound(documentId, tableInstanceId);
        }

        var run = await results.ReadCurrentRunProfileAsync(documentId, periodKey, ct).ConfigureAwait(false);
        if (run is null)
        {
            return new CalculationStepsDto(null, null, null, [], Truncated: false);
        }

        var fact = ModuleProfile.ReadTraceSteps(run.ModulesProfileJson);
        var steps = await traces
            .ReadRowStepsAsync(run.RunId, periodKey, documentId, tableInstanceId, rowKey, MaxSteps, ct)
            .ConfigureAwait(false);

        // What was looked for comes from the inputs: a reader whose inputs are hidden gets neither.
        var shown = steps.Take(MaxSteps).Select(s => (Step: s, Search: scope is null ? StepTraceJson.Search(s) : null)).ToList();
        var misses = new Registries.RegistryMissTexts(registries);

        // Who is denied no registry is asked nothing more.
        var registryLimits = Registries.RegistryAccess.HasLimits(profile);
        var ofRegistries = registryLimits ? shown.ConvertAll(s => StepTableReads.RegistriesOf(s.Step)) : [];
        int? projectId = registryLimits || shown.Exists(s => s.Search is not null)
            ? (await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false)).ProjectId
            : null;
        await misses
            .LoadAsync(shown.Select(s => s.Search?.Registry).OfType<string>().Concat(ofRegistries.SelectMany(r => r.Codes ?? [])), ct).ConfigureAwait(false);

        var recorded = shown.ConvertAll(s => StepTableReads.Of(s.Step));
        var reads = new StepTableReads();
        var key = new PeriodKey(periodKey);
        await reads
            .LoadAsync(recorded, scope is not null, rows, metadata, documentId, key, currentUser.Language, ct)
            .ConfigureAwait(false);
        var readable = scope is not null && key.IsValid && recorded.Exists(r => r.TellsMore)
            ? await MonthOwnerReadScope
                .InPeriodAsync(
                    monthRouter, metadata, documentId, key, await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false), ct)
                .ConfigureAwait(false)
            : scope;

        // The registries are common to all documents: they are asked for every reader, also for who sees the whole document. As on the page, only
        // a denial hides.
        bool WithoutRegistry(int step)
            => registryLimits && projectId is { } project
               && (ofRegistries[step].Recorded
                   ? ofRegistries[step].Codes is not { } codes || codes.Any(c => !misses.ShowsNumbersOf(c, profile, project))
                   : Registries.RegistryAccess.IsDeniedAny(profile, project));

        return new CalculationStepsDto(
            run.RunId,
            fact is null ? null : [.. fact.Recorded.Order()],
            fact is null ? null : [.. fact.NotRecorded.Order()],
            [
                .. shown.Select((s, i) =>
                {
                    // One rule for all a step tells beyond its plain inputs: all of it, or only that a part is not shown.
                    var withoutRegistry = WithoutRegistry(i);
                    var hidden = withoutRegistry || (recorded[i].TellsMore && !reads.MayRead(recorded[i], readable));
                    return StepTraceJson.Describe(
                        s.Step, hideArgumentValues: scope is not null, plainInputsOnly: hidden, hideWorkedOut: withoutRegistry,
                        onPage: scope is null && s.Step.IsResult) with
                    {
                        Miss = misses.Of(s.Search, profile, projectId, currentUser.Language),
                        Reads = hidden ? null : reads.Named(recorded[i], currentUser.Language),
                        ReadsHidden = hidden,
                        ReadsLeftOut = !hidden && recorded[i].LeftOut,
                    };
                }),
            ],
            Truncated: steps.Count > MaxSteps);
    }

    private static NotFoundException TableNotFound(long documentId, long tableInstanceId)
        => new(
            "ECR-DOC-0404",
            $"Таблиці {tableInstanceId} у документі {documentId} немає.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0404.document",
                ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
                ["tableInstanceId"] = tableInstanceId.ToString(CultureInfo.InvariantCulture),
            });
}

/// <summary>✎ D-565: кроки рядка в актуальному прогоні.</summary>
/// <param name="RunId">Актуальний прогін; <c>null</c> — документ за період ще не рахували.</param>
/// <param name="RecordedMethodologyIds">Методології, чиї кроки прогін записав; <c>null</c> — прогін до D-565 (факту немає).</param>
/// <param name="NotRecordedMethodologyIds">Методології, чиї кроки прогін НЕ записав (трасування вимкнено); <c>null</c> — як вище.</param>
/// <param name="Steps">Кроки рядка за порядком.</param>
/// <param name="Truncated">Кроків більше за стелю — показано перші.</param>
public sealed record CalculationStepsDto(
    long? RunId,
    IReadOnlyList<int>? RecordedMethodologyIds,
    IReadOnlyList<int>? NotRecordedMethodologyIds,
    IReadOnlyList<CalculationStepDto> Steps,
    bool Truncated);

/// <summary>✎ D-565: один крок рядка.</summary>
/// <param name="Id">Ідентифікатор кроку.</param>
/// <param name="StepOrder">Порядок.</param>
/// <param name="StepCode">Код кроку (формула чи вихід).</param>
/// <param name="Expression">Вираз.</param>
/// <param name="Value">Значення текстом (інваріантна культура); <c>null</c> — числа немає.</param>
/// <param name="Error">Код помилки кроку (<c>#VALUE</c>…); <c>null</c> — крок порахувався.</param>
/// <param name="Failed">Крок упав: помилка, що не є «немає значення» (<c>#NULL</c>).</param>
/// <param name="Masked">Причина маскування в нуль; <c>null</c> — не маскувалось.</param>
/// <param name="SubstanceEntryId">Речовина кроку.</param>
/// <param name="Inputs">Входи кроку, як їх бачила формула.</param>
/// <param name="Miss">The registry search that found nothing; <c>null</c> - another error, not recorded, or this reader may not see it.</param>
/// <param name="Reads">What the step read from other tables; <c>null</c> - nothing, or nothing this reader may see.</param>
/// <param name="ReadsHidden">A part of the step is not shown to this reader.</param>
/// <param name="ReadsLeftOut">The step read more than its record keeps.</param>
public sealed record CalculationStepDto(
    long Id,
    int StepOrder,
    string StepCode,
    string? Expression,
    string? Value,
    string? Error,
    bool Failed,
    string? Masked,
    long? SubstanceEntryId,
    IReadOnlyList<CalculationStepInputDto> Inputs,
    Dto.RegistryMissDto? Miss = null,
    IReadOnlyList<CalculationStepReadDto>? Reads = null,
    bool ReadsHidden = false,
    bool ReadsLeftOut = false);

/// <summary>✎ D-565: вхід кроку.</summary>
/// <param name="Kind">Вид: <c>arg</c>, <c>const</c>, <c>formula</c>, <c>period</c>.</param>
/// <param name="Code">Код аргументу, константи чи формули; для періоду — властивість.</param>
/// <param name="Value">Значення текстом; <c>null</c> — порожньо або приховано від читача.</param>
/// <param name="Unit">Код одиниці.</param>
public sealed record CalculationStepInputDto(string Kind, string Code, string? Value, string? Unit);

/// <summary>Розбір <c>TraceJson</c> кроку (v1 або голий код помилки старих кроків) у DTO.</summary>
internal static class StepTraceJson
{
    /// <summary>The registry search the error of the step comes from; <c>null</c> - none is recorded.</summary>
    /// <param name="step">Recorded step.</param>
    public static (string Registry, string Value)? Search(CalculationStepRecord step)
    {
        // Most steps have no such part: they are not parsed twice.
        if (step.TraceJson is not { } json || !json.Contains("\"miss\":", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("miss", out var miss)
                   && Text(miss, "registry") is { } registry && Text(miss, "value") is { } value
                ? (registry, value)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Крок для читача.</summary>
    /// <param name="step">Записаний крок.</param>
    /// <param name="hideArgumentValues">Не віддавати значення аргументів-комірок (читач з обмеженнями).</param>
    /// <param name="plainInputsOnly">Leave out the inputs read by month.</param>
    /// <param name="hideWorkedOut">Leave out what was worked out: the value of the step and of its variables and constants.</param>
    /// <param name="onPage">The page of the document shows this reader the result of the step: its value stays.</param>
    public static CalculationStepDto Describe(
        CalculationStepRecord step, bool hideArgumentValues, bool plainInputsOnly = false, bool hideWorkedOut = false, bool onPage = false)
    {
        string? error = null;
        var inputs = new List<CalculationStepInputDto>();

        if (step.TraceJson is { Length: > 0 } json)
        {
            if (json.TrimStart().StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    error = Text(root, "error");

                    // A formula of a library is not the result with the same code.
                    onPage &= !root.TryGetProperty("source", out _);
                    if (root.TryGetProperty("inputs", out var list) && list.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var input in list.EnumerateArray())
                        {
                            if (plainInputsOnly && input.TryGetProperty("shownOnly", out _))
                            {
                                continue;
                            }

                            var kind = Text(input, "kind") ?? "?";
                            var code = Text(input, "code") ?? Text(input, "prop") ?? "?";
                            var value = (hideArgumentValues && kind == "arg") || (hideWorkedOut && kind is not ("arg" or "period")) ? null : Text(input, "value");
                            inputs.Add(new CalculationStepInputDto(kind, code, value, Text(input, "unit")));
                        }
                    }
                }
                catch (JsonException)
                {
                    error = json;
                }
            }
            else
            {
                // Кроки до HSE301 A3b: у TraceJson — лише код помилки.
                error = json;
            }
        }

        return new CalculationStepDto(
            step.Id,
            step.StepOrder,
            step.StepCode,
            hideWorkedOut && step.StepCode == CalculationStepRecord.CategoryRuleCode
                ? step.Expression?.Split(CalculationStepRecord.KeyMark, 2)[0]
                : step.Expression,
            hideWorkedOut && !onPage ? null : step.Value?.ToString(CultureInfo.InvariantCulture),
            error,
            Failed: error is not null && !string.Equals(error, "#NULL", StringComparison.Ordinal),
            hideWorkedOut || step.Masked == Domain.Enums.MaskedZeroReason.None ? null : step.Masked.ToString(),
            step.SubstanceEntryId,
            inputs);
    }

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(name, out var value)
           && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText()
            : null;
}
