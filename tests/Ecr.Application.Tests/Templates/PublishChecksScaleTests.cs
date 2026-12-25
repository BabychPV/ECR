using System.Reflection;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Parsing;
using Ecr.TestKit;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Application.Tests.Templates;

/// <summary>
/// P-4 (аудит 2026-11-10): публікація шаблону — без квадратичних кроків під блоком версії (виробники комірок через
/// <c>RecalculationPlanBuilder.ProducerIndex</c>, запис <c>EvaluationOrder</c> за словником, лінійний Кан у
/// <c>TopologicalSorter</c>), і з ТИМ САМИМ порядком обчислення, що й до зміни.
/// </summary>
/// <remarks>
/// Мутації: повернути перебір <c>table.Formulas</c> × <c>FormulaOutputs.Produces</c> у <c>PublishChecks.DependsOn</c>
/// або пошук <c>SelectMany(...).FirstOrDefault</c> на кожен id — тест кількості читань червоний; переставити кандидатів не в
/// порядку <c>TableDef.Formulas</c> чи загубити самопосилання — тест порядку червоний.
/// </remarks>
public sealed class PublishChecksScaleTests(ITestOutputHelper output)
{
    private readonly RealFormulaEngine _engine = new();

    /// <summary>
    /// Порядок обчислення на структурі з усіма областями формул (колонкова, рядкова, комірочна), посиланнями між
    /// таблицями й незалежними гілками — літерали зафіксовано прогоном на коді ДО P-4.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.4")]
    public void Порядок_і_залежності_публікації_не_змінились()
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("S");
        var tables = new List<(TableDef Table, List<ColumnDef> Columns, List<RowDef> Rows)>();
        for (var t = 0; t < 3; t++)
        {
            var table = builder.Table(sheet, $"T{t}");
            var columns = new List<ColumnDef> { builder.Column(table, "A") };
            for (var c = 1; c <= 3; c++)
            {
                columns.Add(builder.Column(table, $"F{c}"));
            }

            var rows = Enumerable.Range(1, 4).Select(r => builder.Row(table, $"R{r}", r)).ToList();
            tables.Add((table, columns, rows));
        }

        var formulas = new List<FormulaDef>();

        // T0: комірочні ланцюжки F1 ← A, F2 ← F1, у зворотному порядку оголошення (щоб порядок не збігався з id).
        var (t0, c0, r0) = tables[0];
        foreach (var row in r0)
        {
            formulas.Add(builder.Formula(t0, "[F1] * 2", FormulaScope.Cell, c0[2], row));
        }

        foreach (var row in r0)
        {
            formulas.Add(builder.Formula(t0, "[A] + 1", FormulaScope.Cell, c0[1], row));
        }

        // T0: колонкова F3 ← F2.
        formulas.Add(builder.Formula(t0, "[F2] + [A]", FormulaScope.Column, c0[3]));

        // T1: колонкові, перша читає T0 між таблицями.
        var (t1, c1, _) = tables[1];
        formulas.Add(builder.Formula(t1, "[T0].[R2].[F3] + [T0].[R1].[F2]", FormulaScope.Column, c1[1]));
        formulas.Add(builder.Formula(t1, "[F1] - 1", FormulaScope.Column, c1[2]));

        // T2: незалежна гілка й гілка, що читає T1.
        var (t2, c2, r2) = tables[2];
        formulas.Add(builder.Formula(t2, "[T1].[R1].[F2] * 3", FormulaScope.Cell, c2[3], r2[0]));
        formulas.Add(builder.Formula(t2, "7", FormulaScope.Column, c2[1]));
        formulas.Add(builder.Formula(t2, "[F1] + [A]", FormulaScope.Cell, c2[2], r2[1]));

        // T3: рядкова область (весь рядок R1), що читає T1.
        var t3 = builder.Table(sheet, "T3");
        builder.Column(t3, "A");
        builder.Column(t3, "B");
        var r3 = builder.Row(t3, "R1", 1);
        formulas.Add(builder.Formula(t3, "[T1].[R3].[F2] + 1", FormulaScope.Row, row: r3));

        var version = builder.Version();

        var diagnostics = Run(version);
        Assert.Empty(diagnostics);

        var order = formulas.OrderBy(f => f.EvaluationOrder).Select(f => formulas.IndexOf(f)).ToList();
        output.WriteLine(string.Join(", ", order));

        Assert.Equal(ExpectedOrder, order);
    }

    /// <summary>
    /// Four times the formulas of one table (<c>[F{c-1}]</c> of the same row) read exactly four times as many rows, columns and formulas of the
    /// template; a step that goes through all of them for each formula reads sixteen times as many. Counted, not timed: the time of the same
    /// code grew 4.5 to 12.4 times, by the machine it ran on.
    /// </summary>
    /// <remarks>
    /// The one thing the count does not see is <c>Formulas.Where(...)</c> itself: LINQ reads a <see cref="List{T}"/> past its interface. What
    /// such a loop does for each formula (the key of its row) is counted.
    /// </remarks>
    [Theory]
    [InlineData(nameof(PublishChecks.Run))]
    [InlineData(nameof(PublishChecks.Dependencies))]
    [InlineData(nameof(PublishChecks.CheckGroupLookupFormulas))]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Publishing_reads_the_template_in_proportion_to_its_formulas(string step)
    {
        var (small, large) = (ReadsOf(rowCount: 50), ReadsOf(rowCount: 200));
        output.WriteLine($"{step}: {small} elements for 500 formulas, {large} for 2,000");

        Assert.True(small.Rows + small.Formulas > 0, "Nothing is counted.");
        Assert.Equal((4 * small.Rows, 4 * small.Formulas), large);

        (long Rows, long Formulas) ReadsOf(int rowCount)
        {
            var version = Chains(rowCount);
            var table = version.Sheets[0].Tables[0];
            var rows = CountedList<RowDef>.Into(table, "_rows");
            var formulas = CountedList<FormulaDef>.Into(table, "_formulas");
            Assert.Empty(step switch
            {
                nameof(PublishChecks.Run) => Run(version),
                nameof(PublishChecks.Dependencies) => DependenciesOf(version),
                _ => PublishChecks.CheckGroupLookupFormulas(version, new HashSet<int> { GroupRegistry }, _engine),
            });
            return (rows.Reads, formulas.Reads);
        }

        // Each formula reads one cell: the result is there, and nothing is wrong with it.
        IReadOnlyList<ExpressionDiagnostic> DependenciesOf(TemplateVersion version)
        {
            Assert.Equal(version.Sheets[0].Tables[0].Formulas.Count, PublishChecks.Dependencies(version, _engine).Count);
            return [];
        }
    }

    /// <summary>
    /// The row a formula stands in: the first row of its id gives the key, a row that is not there gives none, and two rows of one key both
    /// give it. Edges, order and messages were written down on the code that searched the rows for each formula.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void The_first_row_of_an_id_gives_the_key_of_a_formula()
    {
        var version = OddRows("[A] + 1");
        var formulas = version.Sheets[0].Tables[0].Formulas;
        var place = formulas.Select((f, i) => (f.Id, i)).ToDictionary(x => x.Id, x => x.i);

        var edges = PublishChecks.Dependencies(version, _engine).Select(d => $"{place[d.FormulaDefId!.Value]}:{d.RowKey ?? "-"}").ToList();
        Assert.Empty(Run(version));
        var order = formulas.OrderBy(f => f.EvaluationOrder).Select(f => place[f.Id]).ToList();
        var said = Run(OddRows("[F] + [Nowhere]")).Select(d => $"{d.Code} {d.MessageKey} {string.Join(",", d.MessageParams?.Values ?? [])}").ToList();

        Assert.Equal(["0:one", "1:one", "2:same", "3:same", "4:-", "5:-", "6:same", "7:one"], edges);
        Assert.Equal([5, 6, 7, 4, 2, 3, 0, 1], order);
        Assert.Equal(
            [.. Enumerable.Repeat("ECR-TMPL-4222 expr.ref.unknownColumn Nowhere,T", 3), $"ECR-TMPL-4221 expr.cycleSelf {formulas[7].Id}"], said);
    }

    /// <summary>
    /// Rows by position: 0 and 1 have one id, 2 and 3 have one key, 4 is not in the table any more. Column G (declared first) reads F of its
    /// row, F has the formula given. Nothing in the product makes such a table; the check reads what it is given.
    /// </summary>
    private static TemplateVersion OddRows(string formulaOfF)
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var table = builder.Table(builder.Sheet("S"), "T");
        builder.Column(table, "A");
        var (first, second) = (builder.Column(table, "F"), builder.Column(table, "G"));
        string[] keys = ["one", "two", "same", "twin", "gone"];
        var rows = keys.Select((key, i) => builder.Row(table, key, i + 1)).ToList();
        typeof(Entity<int>).GetProperty(nameof(RowDef.Id))!.SetValue(rows[1], rows[0].Id);
        typeof(RowDef).GetProperty(nameof(RowDef.RowKeyValue))!.SetValue(rows[3], rows[2].RowKeyValue);
        foreach (var row in rows)
        {
            builder.Formula(table, "[F] * 2", FormulaScope.Cell, second, row);
        }

        // One formula for one cell: the rows of one id and of one key get one.
        foreach (var row in new[] { rows[4], rows[3], rows[1] })
        {
            builder.Formula(table, formulaOfF, FormulaScope.Cell, first, row);
        }

        ((List<RowDef>)typeof(TableDef).GetField("_rows", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(table)!).Remove(rows[4]);
        return builder.Version();
    }

    /// <summary>The list of an entity that counts the elements read through the interface the entity gives out.</summary>
    private sealed class CountedList<T>(IEnumerable<T> items) : List<T>(items), IReadOnlyList<T>
    {
        public long Reads { get; private set; }

        T IReadOnlyList<T>.this[int index]
        {
            get
            {
                Reads++;
                return this[index];
            }
        }

        public static CountedList<T> Into(TableDef table, string field)
        {
            var place = typeof(TableDef).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!;
            var counted = new CountedList<T>((List<T>)place.GetValue(table)!);
            place.SetValue(table, counted);
            return counted;
        }

        IEnumerator<T> IEnumerable<T>.GetEnumerator()
        {
            for (var i = 0; i < Count; i++)
            {
                Reads++;
                yield return this[i];
            }
        }
    }

    /// <summary>The registry of the group column in <see cref="Chains"/>.</summary>
    private const int GroupRegistry = 77;

    /// <summary>One table with ten formulas in a row, each of them reads the cell before it.</summary>
    private static TemplateVersion Chains(int rowCount)
    {
        const int formulaColumns = 10;
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var table = builder.Table(builder.Sheet("S"), "T");
        var columns = Enumerable.Range(0, formulaColumns + 1).Select(c => builder.Column(table, $"F{c}")).ToList();
        builder.Column(table, "G", CellDataType.Lookup).SetLookup(GroupRegistry);
        for (var r = 1; r <= rowCount; r++)
        {
            var row = builder.Row(table, $"R{r}", r);
            for (var c = 1; c <= formulaColumns; c++)
            {
                builder.Formula(table, $"[F{c - 1}] + 1", FormulaScope.Cell, columns[c], row);
            }
        }

        return builder.Version();
    }

    /// <summary>Порядок формул (індекс у переліку оголошення) за <c>EvaluationOrder</c>, зафіксований до P-4.</summary>
    private static readonly int[] ExpectedOrder = [4, 5, 6, 7, 8, 12, 0, 1, 2, 3, 13, 9, 10, 11, 14];

    private IReadOnlyList<ExpressionDiagnostic> Run(TemplateVersion version)
    {
        var snapshot = PublishChecks.Snapshot(version);
        return PublishChecks.Run(
            version,
            _engine,
            new SnapshotTypeContext(snapshot),
            new SnapshotUnitContext(snapshot, UnitCatalogSnapshot.Empty));
    }
}
