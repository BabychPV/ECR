// tests/Ecr.Application.Tests/ReportDatasets/ReportDatasetLegacySpecJsonTests.cs
using System.Text.Json;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Xunit;

namespace Ecr.Application.Tests.ReportDatasets;

/// <summary>
/// ✎ integ-calc-pi-3-datasets AC-1: «JSON-схема <c>CurrentSchema</c> сумісна (старі описи читаються)». Опис звітного набору,
/// збережений ДО того, як зʼявилась форма <see cref="ReportDatasetSourceShape.CalcSubject"/> і поле
/// <see cref="DatasetSourceSpec.CalcSubjectCode"/> (файл обміну, журнал), читається тим самим кодом: набір виходить той самий,
/// джерела — таблиці шаблону, а валідатор дає той самий вердикт, що й для опису, зібраного в коді.
/// </summary>
/// <remarks>
/// Мутаційні докази (локально, не в коміті): (1) зробити <c>CalcSubjectCode</c> обовʼязковим у JSON
/// (<c>[JsonRequired]</c> на параметрі) → <c>Опис_без_полів_потоку_читається…</c> кидає <c>JsonException</c>;
/// (2) підняти <c>ReportDatasetSpec.CurrentSchema</c> до 2 без читання старого опису → перевірка <c>Schema</c> червона;
/// (3) перенумерувати <c>ReportDatasetSourceShape</c> (CalcSubject = 1) або перейменувати <c>monthRows</c> → форма
/// другого джерела не збігається; (4) прибрати <c>JsonStringEnumConverter</c> з <c>SerializerOptions</c> → рядки форми
/// не читаються.
/// </remarks>
public sealed class ReportDatasetLegacySpecJsonTests
{
    /// <summary>Опис у формі до integ-calc-pi-3: без <c>calcSubjectCode</c>, без <c>joins</c>, форми — рядками.</summary>
    private const string LegacyJson = """
        {
          "schema": 1,
          "code": "WaterIntake",
          "name": { "en": "Water intake" },
          "consumer": "SSRS: Water report",
          "columns": [
            { "code": "Volume", "kind": "number" },
            { "code": "Note", "kind": "text" }
          ],
          "sources": [
            {
              "label": "old",
              "templateCode": "Land",
              "sheetCode": "Water",
              "tableCode": "WaterOld",
              "shape": "wide",
              "toYearMonth": 202606,
              "map": {
                "Volume": { "kind": "column", "column": "Vol" },
                "Note": { "kind": "column", "column": "Note" }
              }
            },
            {
              "label": "new",
              "templateCode": "Land",
              "sheetCode": "Water",
              "tableCode": "WaterNew",
              "shape": "monthRows",
              "fromYearMonth": 202607,
              "succeeds": 1,
              "map": {
                "Volume": { "kind": "column", "column": "Volume" },
                "Note": { "kind": "column", "column": "Comment" }
              }
            }
          ]
        }
        """;

    private static readonly ReportDatasetLimits Limits = new();

    private static readonly Dictionary<int, DatasetSourceSchema> Schemas = new()
    {
        [1] = new DatasetSourceSchema(
            "v_Land_Water_WaterOld",
            Exists: true,
            [
                new DatasetSourceColumn("_PeriodKey", "int", ReportDatasetColumnKind.Number, IsService: true, IsCompanion: false),
                new DatasetSourceColumn("Vol", "decimal", ReportDatasetColumnKind.Number, false, false),
                new DatasetSourceColumn("Note", "nvarchar", ReportDatasetColumnKind.Text, false, false),
            ]),
        [2] = new DatasetSourceSchema(
            "v_Land_Water_WaterNew_m",
            Exists: true,
            [
                new DatasetSourceColumn("_PeriodKey", "int", ReportDatasetColumnKind.Number, true, false),
                new DatasetSourceColumn("Volume", "decimal", ReportDatasetColumnKind.Number, false, false),
                new DatasetSourceColumn("Comment", "nvarchar", ReportDatasetColumnKind.Text, false, false),
            ]),
    };

    [Fact]
    public void Опис_без_полів_потоку_читається_тим_самим_набором()
    {
        var spec = JsonSerializer.Deserialize<ReportDatasetSpec>(LegacyJson, ReportDatasetSpec.SerializerOptions);

        Assert.NotNull(spec);
        Assert.Equal(ReportDatasetSpec.CurrentSchema, spec.Schema);
        Assert.Equal("WaterIntake", spec.Code);
        Assert.Equal("Water intake", spec.Name["en"]);
        Assert.Equal(["Volume", "Note"], spec.Columns.Select(c => c.Code));
        Assert.Equal(2, spec.Sources.Count);

        var old = spec.Sources[0];
        Assert.Equal(ReportDatasetSourceShape.Wide, old.Shape);
        Assert.Equal(("Land", "Water", "WaterOld"), (old.TemplateCode, old.SheetCode, old.TableCode));
        Assert.Null(old.CalcSubjectCode);
        Assert.Null(old.Joins);
        Assert.Equal(202606, old.ToYearMonth);

        var next = spec.Sources[1];
        Assert.Equal(ReportDatasetSourceShape.MonthRows, next.Shape);
        Assert.Null(next.CalcSubjectCode);
        Assert.Equal(1, next.Succeeds);
        Assert.Equal(202607, next.FromYearMonth);
        Assert.Equal("Comment", next.Map["Note"].Column);
        Assert.Equal(ReportDatasetMapKind.Column, next.Map["Volume"].Kind);
    }

    [Fact]
    public void Старий_опис_проходить_валідатор_без_помилок_і_попереджень()
    {
        var spec = JsonSerializer.Deserialize<ReportDatasetSpec>(LegacyJson, ReportDatasetSpec.SerializerOptions)!;

        // Без переліку потоків (calcSubjects = null): для таблиць шаблону код потоку не звіряється й не потрібен.
        var diagnostics = ReportDatasetValidator.Validate(spec, null, Schemas, Limits);

        Assert.DoesNotContain(diagnostics, d => d.Level != DatasetDiagnosticLevel.Info);
    }

    [Fact]
    public void Старий_опис_після_запису_у_нову_форму_не_отримує_полів_потоку()
    {
        var spec = JsonSerializer.Deserialize<ReportDatasetSpec>(LegacyJson, ReportDatasetSpec.SerializerOptions)!;

        var written = JsonSerializer.Serialize(spec, ReportDatasetSpec.SerializerOptions);

        // null-поля не пишуться (WhenWritingNull): файл обміну старого набору лишається байт-у-байт читабельним старим кодом.
        Assert.DoesNotContain("calcSubjectCode", written, StringComparison.Ordinal);
        Assert.DoesNotContain("calcSubject", written, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"base\"", written, StringComparison.OrdinalIgnoreCase); // F399
        var again = JsonSerializer.Deserialize<ReportDatasetSpec>(written, ReportDatasetSpec.SerializerOptions)!;
        Assert.Equal(spec.Sources.Select(s => (s.TableCode, s.Shape)), again.Sources.Select(s => (s.TableCode, s.Shape)));
    }
}
