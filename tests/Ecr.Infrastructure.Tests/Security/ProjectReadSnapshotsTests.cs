using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>
/// P-6 (аудит 2026-11-10): знімок-обʼєднання багатоверсійного проєкту будується раз на набір ЕКЗЕМПЛЯРІВ знімків
/// версій, а не на кожне звернення (зріз, PATCH, перелік документів).
/// </summary>
/// <remarks>
/// ⛔ Мутаційний доказ: приберіть кеш у <c>ProjectReadSnapshots.Merge</c> — «той самий набір → той самий обʼєкт»
/// червоніє. Кеш, що не дивиться на екземпляр іншої версії (лише на її Id), зламав би «нова ревізія версії» — це
/// шлях прав, застаріла структура показала б не ті колонки.
/// </remarks>
public sealed class ProjectReadSnapshotsTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "P-6")]
    public void Той_самий_набір_екземплярів_дає_той_самий_обʼєкт()
    {
        var current = Version(3, "S3", "T", "A", "B");
        var v1 = Version(1, "S1", "T", "A");
        var v2 = Version(2, "S2", "T", "A");

        var first = ProjectReadSnapshots.Merge(7, current, [v1, v2]);
        var second = ProjectReadSnapshots.Merge(7, current, [v1, v2]);

        Assert.Same(first, second);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "P-6")]
    public void Нова_ревізія_версії_дає_нове_обʼєднання_з_її_колонками()
    {
        var current = Version(3, "S3", "T", "A");
        var v1 = Version(1, "S1", "T", "A");
        var v2 = Version(2, "S2", "T", "A");
        var first = ProjectReadSnapshots.Merge(7, current, [v1, v2]);

        // Та сама версія (Id = 2), але інший екземпляр знімка з новою колонкою — так приходить нова ревізія з кешу метаданих.
        var v2Next = Version(2, "S2", "T", "A", "NEW");
        var second = ProjectReadSnapshots.Merge(7, current, [v1, v2Next]);

        Assert.NotSame(first, second);
        var added = v2Next.ColumnsById.Keys.Except(v2.ColumnsById.Keys).ToList();
        Assert.NotEmpty(added);
        Assert.All(added, id => Assert.True(second.ColumnsById.ContainsKey(id)));
        Assert.All(added, id => Assert.False(first.ColumnsById.ContainsKey(id)));

        // Інший склад версій проєкту — теж окреме обʼєднання.
        Assert.NotSame(second, ProjectReadSnapshots.Merge(7, current, [v1]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "P-6")]
    public void Вміст_обʼєднання_аркуші_всіх_версій_колонки_й_рядки_поточна_перемагає()
    {
        var current = Version(3, "S3", "T", "A");
        var v1 = Version(1, "S1", "T", "A", "B");

        var merged = ProjectReadSnapshots.Merge(7, current, [v1]);

        Assert.Equal(current.TemplateVersionId, merged.TemplateVersionId);
        Assert.Equal(
            [.. current.Sheets.Select(s => s.Id), .. v1.Sheets.Select(s => s.Id)],
            merged.Sheets.Select(s => s.Id).ToList());
        Assert.Equal(
            current.ColumnsById.Keys.Union(v1.ColumnsById.Keys).Order().ToList(),
            merged.ColumnsById.Keys.Order().ToList());
        Assert.Equal(
            current.RowsByKey.Keys.Union(v1.RowsByKey.Keys).Order().ToList(),
            merged.RowsByKey.Keys.Order().ToList());
        Assert.All(current.ColumnsById, c => Assert.Same(c.Value, merged.ColumnsById[c.Key]));

        // Вихідні знімки не змінено: обʼєднання — нові словники.
        Assert.Single(current.Sheets);
        Assert.DoesNotContain(v1.ColumnsById.Keys.Except(current.ColumnsById.Keys).First(), current.ColumnsById.Keys);
    }

    /// <summary>Two projects may have the same versions from different months.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "ФВ-6.6")]
    public void Projects_with_other_months_have_a_snapshot_of_their_own()
    {
        var current = Version(3, "S3", "T", "A");
        var v1 = Version(1, "S1", "T", "A");
        TimelineEntry[] spring = [new(202601, 1), new(202604, 3)];
        TimelineEntry[] summer = [new(202601, 1), new(202607, 3)];

        var first = ProjectReadSnapshots.Merge(7, current, [v1], spring);
        var second = ProjectReadSnapshots.Merge(8, current, [v1], summer);

        Assert.Equal(spring, first.VersionsByMonth);
        Assert.Equal(summer, second.VersionsByMonth);
        Assert.Same(first, ProjectReadSnapshots.Merge(7, current, [v1], [.. spring]));
    }

    /// <summary>The same versions with a table and a column that a move renamed: they are told, and not taken from the snapshot of a project without the rename.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "ФВ-6.6")]
    public void What_a_move_renamed_is_told_in_a_snapshot_of_its_own()
    {
        var current = Version(3, "S3", "NEW", "B");
        var v1 = Version(1, "S1", "OLD", "A");
        var (older, newer) = (v1.Sheets[0].Tables[0].Id, current.Sheets[0].Tables[0].Id);
        var (olderColumn, newerColumn) = (v1.Sheets[0].Tables[0].Columns[0].Id, current.Sheets[0].Tables[0].Columns[0].Id);
        ColumnPathMapper.RenamedRow[] tables =
        [
            new(older, 1, 7, "S/OLD", "OLD", 0, false),
            new(newer, 3, 7, "S/NEW", "NEW", 0, false),
            new(older, 0, 0, "", "", newer, false),
        ];
        ColumnPathMapper.RenamedRow[] columns =
        [
            new(olderColumn, 1, 7, "S/OLD/A", "A", 0, false),
            new(newerColumn, 3, 7, "S/NEW/B", "B", 0, false),
            new(olderColumn, 0, 0, "", "", newerColumn, false),
        ];

        var plain = ProjectReadSnapshots.Merge(8, current, [v1]);
        Assert.Null(ProjectReadSnapshots.Find(7, current, [v1], [], "7/1"));
        var renamed = ProjectReadSnapshots.Merge(7, current, [v1], renames: new ProjectReadSnapshots.Renames("7/1", tables, columns));

        Assert.Empty(plain.RenamedTables);
        Assert.Empty(plain.RenamedColumns);
        Assert.Equal(new[] { olderColumn, newerColumn }.Order(), renamed.RenamedColumns[olderColumn].Order());
        Assert.Equal(new[] { olderColumn, newerColumn }.Order(), renamed.RenamedColumns[newerColumn].Order());
        Assert.Equal(new[] { older, newer }.Order(), renamed.RenamedTables[older].Order());
        Assert.Equal(new[] { older, newer }.Order(), renamed.RenamedTables[newer].Order());
        Assert.Same(renamed, ProjectReadSnapshots.Find(7, current, [v1], [], "7/1"));
        Assert.Null(ProjectReadSnapshots.Find(7, current, [v1], [], "7/2"));
    }

    /// <summary>
    /// A later version has the former code again beside the new one: a column that may be the same one, though nothing proves it, is among those it is known as.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "ФВ-6.6")]
    public void A_column_in_doubt_is_told_with_the_certain_ones()
    {
        // 1 OLD became 2 NEW. Version 3 has both codes: NEW is the one, OLD may be.
        var current = Version(3, "S", "T", "OLD", "NEW");
        var v1 = Version(1, "S", "T", "OLD");
        var v2 = Version(2, "S", "T", "NEW");
        int Column(TemplateVersionSnapshot version, int index) => version.Sheets[0].Tables[0].Columns[index].Id;
        ColumnPathMapper.RenamedRow[] columns =
        [
            new(Column(v1, 0), 1, 7, "S/T/OLD", "OLD", 0, false),
            new(Column(v2, 0), 2, 7, "S/T/NEW", "NEW", 0, false),
            new(Column(current, 0), 3, 7, "S/T/OLD", "OLD", 0, false),
            new(Column(current, 1), 3, 7, "S/T/NEW", "NEW", 0, false),
            new(Column(v1, 0), 0, 0, "", "", Column(v2, 0), false),
        ];
        var lineage = ColumnPathMapper.Moves(columns).Of(Column(v2, 0));
        Assert.Contains(Column(current, 0), lineage.Doubtful.Except(lineage.Linked));

        var merged = ProjectReadSnapshots.Merge(7, current, [v1, v2], renames: new ProjectReadSnapshots.Renames("7/1", [], columns));

        Assert.Equal(
            new[] { Column(v1, 0), Column(v2, 0), Column(current, 0), Column(current, 1) }.Order(), merged.RenamedColumns[Column(v2, 0)].Order());
    }

    /// <summary>Each move of a project and each change of its months replaces what the project had; the projects without renames share one.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "P-6")]
    public void A_project_keeps_one_snapshot_whatever_it_has_moved_through()
    {
        var current = Version(3, "S3", "T", "A");
        var v1 = Version(1, "S1", "T", "A");
        TimelineEntry[] spring = [new(202601, 1), new(202604, 3)];
        var shared = ProjectReadSnapshots.Merge(1, current, [v1], spring);
        Assert.Same(shared, ProjectReadSnapshots.Merge(2, current, [v1], spring));
        Assert.Equal(1, ProjectReadSnapshots.CountOf(current));

        for (var move = 1; move <= 50; move++)
        {
            ProjectReadSnapshots.Merge(2, current, [v1], spring, new ProjectReadSnapshots.Renames($"2/{move}", [], []));
            ProjectReadSnapshots.Merge(3, current, [v1], [new(202601, 1), new(202601 + move, 3)]);
        }

        Assert.Equal(3, ProjectReadSnapshots.CountOf(current));
        Assert.Same(shared, ProjectReadSnapshots.Find(1, current, [v1], spring, null));
        Assert.NotNull(ProjectReadSnapshots.Find(2, current, [v1], spring, "2/50"));
        Assert.Null(ProjectReadSnapshots.Find(2, current, [v1], spring, "2/49"));

        // Back at the months of the others: what it had alone goes.
        Assert.Same(shared, ProjectReadSnapshots.Merge(3, current, [v1], spring));
        Assert.Equal(2, ProjectReadSnapshots.CountOf(current));
    }

    /// <summary>Версія з одним аркушем і таблицею; Id сутностей не перетинаються між версіями.</summary>
    private static TemplateVersionSnapshot Version(int versionId, string sheet, string table, params string[] columns)
    {
        var builder = new TemplateBuilder { TemplateVersionId = versionId, NextId = versionId * 1000 };
        var s = builder.Sheet(sheet);
        var t = builder.Table(s, table);
        foreach (var column in columns)
        {
            builder.Column(t, column);
        }

        builder.Row(t, "R1", 1);
        return builder.Build();
    }
}
