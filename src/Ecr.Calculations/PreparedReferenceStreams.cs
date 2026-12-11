using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Expressions.Evaluation;

namespace Ecr.Calculations;

/// <summary>
/// ✎ calc-pi-2b: довідкові потоки прив'язки для <c>STREAMVALUE</c> — рядки потоків, які версія читає літералом, прочитані
/// раз до обчислення (<see cref="ScriptCalculationModule"/>), упорядковані за часом для читання «станом на».
/// </summary>
/// <remarks>
/// Потік, якого просили, а рядків у нього немає (невідомий код чи порожній потік), — підготовлений і порожній: <c>#N/A</c>.
/// Потік, якого не просили (код не літералом), — «не підготовлено»: <c>#REF</c>.
/// </remarks>
public sealed class PreparedReferenceStreams : IReferenceStreamLookup
{
    private readonly Dictionary<string, ReferenceStreamRows> _streams;

    private PreparedReferenceStreams(Dictionary<string, ReferenceStreamRows> streams) => _streams = streams;

    /// <summary>Будує потоки з прочитаних рядків.</summary>
    /// <param name="streamCodes">Коди потоків, які версія читає (літерали).</param>
    /// <param name="rows">Рядки цих потоків.</param>
    public static PreparedReferenceStreams Build(
        IEnumerable<string> streamCodes, IEnumerable<CalcSubjectReferenceRow> rows)
    {
        ArgumentNullException.ThrowIfNull(streamCodes);
        ArgumentNullException.ThrowIfNull(rows);

        var byCode = new Dictionary<string, List<ReferenceStreamRow>>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in streamCodes)
        {
            byCode.TryAdd(code, []);
        }

        foreach (var row in rows)
        {
            if (!byCode.TryGetValue(row.StreamCode, out var list))
            {
                continue;
            }

            list.Add(new ReferenceStreamRow(row.RowKey, row.SourceTime, row.RowDate, CalcSubjectValues.FromJson(row.ValuesJson)));
        }

        return new PreparedReferenceStreams(byCode.ToDictionary(
            p => p.Key, p => new ReferenceStreamRows(p.Value), StringComparer.OrdinalIgnoreCase));
    }

    /// <inheritdoc />
    public ReferenceStreamRead Read(string streamCode, DateTime asOf, IReadOnlyList<ReferenceStreamKey> keys)
    {
        ArgumentNullException.ThrowIfNull(streamCode);

        if (!_streams.TryGetValue(streamCode, out var stream))
        {
            return new ReferenceStreamRead(null, ReferenceStreamMiss.NotLoaded);
        }

        return stream.Latest(asOf, keys) is { } row
            ? new ReferenceStreamRead(row, null)
            : new ReferenceStreamRead(null, ReferenceStreamMiss.NoRow);
    }
}
