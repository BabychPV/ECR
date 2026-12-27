using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Calculations;

/// <summary>
/// ✎ integ-calc-subject: обчислення рядків суб'єкта розрахунку методологією без документа (DESIGN-pi-composition-methodology
/// §4.4) — той самий модуль скриптів, що й у документному прогоні, але межі періоду й проєкт джерел <c>DOCVALUE</c>
/// задає суб'єкт, а рядок — віртуальний (екземпляр таблиці 0, документ 0).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Версія — чинна на дату рядка (<c>max EffectiveFrom ≤ дата</c>, як <see cref="Methodology.VersionOn"/>; дата
/// рядка відсутня — кінець періоду). Рядок без чинної версії не рахується і лічиться в
/// <see cref="CalcSubjectEvaluation.RowsWithoutVersion"/> — не тихий нуль.</item>
/// <item>⛔ Лише рушій <see cref="MethodologyEngine.Script"/>: формульний модуль читає аргументи з колонок документа.</item>
/// <item>Трейс не збирається (<see cref="TraceLevel.Off"/>): результати суб'єкта пишуться без <c>calc.CalculationStep</c>.</item>
/// </list>
/// </remarks>
/// <param name="methodologies">Methodologies.</param>
/// <param name="module">The script module.</param>
/// <param name="compositions">Gas compositions; <c>null</c> - nobody says which wrong ones the rows used.</param>
public sealed class CalcSubjectEvaluator(
    IMethodologyStore methodologies, ScriptCalculationModule module, IGasCompositionStore? compositions = null) : ICalcSubjectEvaluator
{
    /// <inheritdoc />
    public async Task<CalcSubjectEvaluation> EvaluateAsync(CalcSubjectEvaluationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var versions = await methodologies.GetPublishedVersionsAsync(request.MethodologyId, ct).ConfigureAwait(false);
        var periodKey = new PeriodKey(request.PeriodKey);
        var outputs = new List<CalculationOutput>(request.Rows.Count);
        var withoutVersion = 0;
        var withErrors = 0;
        var rejected = new List<CalcSubjectRejection>();
        GasRegistriesWithSumCheck? gas = null;
        var gasAsked = false;
        var wrong = new Dictionary<long, decimal>();

        var byVersion = request.Rows
            .Select((r, i) => (Row: r, Number: i + 1, Version: VersionOn(versions, r.Date ?? request.Bounds.PeriodEnd)))
            .ToList();
        withoutVersion = byVersion.Count(x => x.Version is null);

        foreach (var group in byVersion.Where(x => x.Version is not null).GroupBy(x => x.Version!.Id))
        {
            var version = group.First().Version!;
            if (version.Engine != MethodologyEngine.Script)
            {
                throw new DomainException(
                    "ECR-CALC-0422",
                    $"Версія {version.Id} методології {request.MethodologyId} не на рушії Script: розрахунок без документа "
                    + "рахує лише скрипти.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-CALC-0422.calcSubjectEngine",
                        ["methodologyVersionId"] = version.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    });
            }

            var descriptor = new MethodologyDescriptor(
                request.MethodologyId,
                version.Id,
                version.Version,
                version.Version,
                version.Level,
                version.NumericMode,
                version.CalendarMode,
                TraceLevel.Off,
                version.Engine);

            var binding = await module
                .PrepareAsync(
                    descriptor,
                    0,
                    periodKey,
                    registries: null,
                    new ScriptPrepareOptions { PeriodBounds = request.Bounds, SourceProjectId = request.SourceProjectId },
                    ct)
                .ConfigureAwait(false);

            // ✎ sync-months-outside-project (AC-2): which source value a row asked for and did not get, so that a
            // rejection caused by missing source data is explained by the source and the month, not by the script variable.
            var sources = binding.SourceDocuments is { } lookup ? new RowSourceMisses(lookup) : null;
            if (sources is not null)
            {
                binding = binding with { SourceDocuments = sources };
            }

            // A wrong composition is used as it is, but the month says so, as a document does.
            CompositionReads? reads = null;
            if (compositions is not null && binding.Registries is { } snapshot)
            {
                if (!gasAsked)
                {
                    gas = await compositions.FindRegistriesWithSumCheckAsync(ct).ConfigureAwait(false);
                    gasAsked = true;
                }

                if (gas is not null)
                {
                    reads = new CompositionReads(gas);
                    binding = binding with { Registries = reads.Watch(snapshot), WatchRegistries = reads.Watch };
                }
            }

            foreach (var (row, number, _) in group)
            {
                sources?.Reset();
                var input = new CalculationInput(descriptor, 0, 0, periodKey, row.Key, row.Arguments);
                CalculationOutput output;
                try
                {
                    output = await module.ExecuteAsync(binding, input, ct).ConfigureAwait(false);
                }
                catch (DomainException error) when (GenericCalculationModule.IsCategoryRuleRowFailure(error))
                {
                    // ✎ integ-flert-methodologies: відхилений рядок (D-580: немає складу, кейсу, HSE400 місяця…) — без
                    // результату, а не зупинка всього прогону на першому такому рядку.
                    rejected.Add(new CalcSubjectRejection(row.Key, Reason(error), number)
                    {
                        MissingSourceTemplate = sources?.FirstMissingTemplate,
                    });
                    outputs.Add(new CalculationOutput(0, row.Key, [], []));
                    continue;
                }

                if (output.StepError is not null)
                {
                    withErrors++;
                }

                outputs.Add(output);
            }

            foreach (var (entry, sum) in reads?.TakeNew() ?? [])
            {
                wrong[entry] = sum;
            }
        }

        return new CalcSubjectEvaluation(outputs, withoutVersion, withErrors)
        {
            Rejections = rejected,
            Compositions = [.. wrong.Select(w => new CalcSubjectComposition(w.Key, w.Value))],
        };
    }

    /// <summary>
    /// ✎ sync-months-outside-project (AC-2): the source lookup of one row — the first template whose value was asked for
    /// and not found (no source document, no month, no value). Reads go to the prepared lookup unchanged.
    /// </summary>
    private sealed class RowSourceMisses(Ecr.Expressions.Evaluation.ISourceDocumentLookup inner)
        : Ecr.Expressions.Evaluation.ISourceDocumentLookup
    {
        /// <summary>First template without a value in the current row; <c>null</c> — none.</summary>
        public string? FirstMissingTemplate { get; private set; }

        /// <summary>Starts a new row.</summary>
        public void Reset() => FirstMissingTemplate = null;

        public Ecr.Expressions.Evaluation.SourceDocumentRead Read(string templateCode, int year, int month, string table, string row)
        {
            var read = inner.Read(templateCode, year, month, table, row);
            if (read.Value is null)
            {
                FirstMissingTemplate ??= templateCode;
            }

            return read;
        }

        public void Note(string templateCode, Ecr.Expressions.Evaluation.SourceDocumentMiss miss)
        {
            FirstMissingTemplate ??= templateCode;
            inner.Note(templateCode, miss);
        }
    }

    /// <summary>Причина відхилення: умова <c>reject when</c> (текст) або причина <c>registry as of</c>.</summary>
    private static string Reason(DomainException error)
        => error.Details is { } details
           && (details.TryGetValue("expression", out var expression) || details.TryGetValue("reason", out expression))
           && expression is string text
            ? text
            : error.Message;

    /// <summary>Версія, чинна на дату: найбільший <c>EffectiveFrom ≤ дата</c> (правило <see cref="Methodology.VersionOn"/>).</summary>
    /// <param name="versions">Опубліковані версії.</param>
    /// <param name="date">Дата рядка.</param>
    internal static MethodologyVersion? VersionOn(IReadOnlyList<MethodologyVersion> versions, DateOnly date)
        => versions
            .Where(v => v.EffectiveFrom is not null && v.EffectiveFrom <= date)
            .OrderByDescending(v => new MethodologyVersionKey(v.EffectiveFrom, v.Version, v.Id), MethodologyVersionKey.Currency)
            .FirstOrDefault();
}
