using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>
/// ✎ fx-issues-counters-1215 (огляд L, п. 1): текст із самих пробілів — «порожньо» і в зрізі подання. Інакше комірка з
/// <c>''</c>, записана у зріз до нормалізації як <c>("", null)</c>, після нормалізації (порожньо → <c>(null, null)</c>)
/// давала б <see cref="ApprovalSnapshotRefresh.SheetChanged"/> = так: затвердження перераховувало б аркуш і писало новий
/// зріз, а порівняння версій показувало б фантомну зміну.
/// </summary>
/// <remarks>
/// Параметризовано видами «пробілів» і обома формами payload (масив / конверт із шапкою). ⛔ Без фіксу червоні:
/// <c>EncodeTyped</c> писав пробіли значенням, <c>Read</c> повертав їх як є.
/// </remarks>
public sealed class BlankTextSnapshotTests
{
    private static readonly HashSet<int> Sheet = [10, 11];

    public static TheoryData<string, bool> Cases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var blank in new[] { "", "   ", "\t", " ", " " })
        {
            data.Add(blank, false);
            data.Add(blank, true);
        }

        return data;
    }

    private static string Payload(IEnumerable<SubmissionPayloadCell> cells, bool envelope)
        => envelope
            ? JsonSerializer.Serialize(new
            {
                cells = cells.ToList(),
                header = new SortedDictionary<string, SubmissionPayloadHeaderValue>(StringComparer.Ordinal) { ["code"] = new("v", null) },
            })
            : JsonSerializer.Serialize(cells.ToList());

    private static CellRecord Cell(long row, int column, CellValueData value)
        => new(new CellAddress(new PeriodKey(202601), row, column), 1, value);

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [MemberData(nameof(Cases))]
    public void Старий_зріз_із_пробілами_дорівнює_нормалізованим_живим_даним(string blank, bool envelope)
    {
        var snapshot = Payload([new(1, 10, "1.5", null), new(1, 11, blank, null)], envelope);
        var live = SubmissionPayload.Write([Cell(1, 10, new CellValueData { ValueNumeric = 1.5m }), Cell(1, 11, CellValueData.Empty)]);

        Assert.False(ApprovalSnapshotRefresh.SheetChanged(snapshot, live, Sheet));
        Assert.Null(SubmissionPayload.Read(snapshot)[1].Value);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [MemberData(nameof(Cases))]
    public void Пробіли_і_порожнеча_дають_той_самий_payload_і_хеш(string blank, bool envelope)
    {
        _ = envelope;
        var withBlank = SubmissionPayload.Write([Cell(1, 11, new CellValueData { ValueString = blank })]);
        var empty = SubmissionPayload.Write([Cell(1, 11, CellValueData.Empty)]);

        Assert.Equal(empty, withBlank);
        Assert.Equal(SubmissionPayloadSource.Hash(empty), SubmissionPayloadSource.Hash(withBlank));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [MemberData(nameof(Cases))]
    public void Справжня_зміна_з_пробілів_на_текст_лишається_зміною(string blank, bool envelope)
    {
        var snapshot = Payload([new(1, 11, blank, null)], envelope);
        var live = SubmissionPayload.Write([Cell(1, 11, new CellValueData { ValueString = "x" })]);

        Assert.True(ApprovalSnapshotRefresh.SheetChanged(snapshot, live, Sheet));
    }
}
