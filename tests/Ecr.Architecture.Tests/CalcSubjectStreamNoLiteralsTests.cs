using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// ✎ integ-calc-pi-1 (людина 10.12, ПОСТІЙНО: «усе налаштовується»): код потоків розрахунку з PI не знає жодного
/// конкретного потоку, вʼюхи, форми чи обʼєкта — імена приходять лише з конфігурації (<c>calc.CalcSubject*</c>).
/// </summary>
/// <remarks>
/// Сторож дивиться весь текст файлів потоку (і коментарі теж): назва конкретного потоку в коментарі — перший крок до
/// гілки <c>if</c> під нього. Сід із конфігурацією потоків (дані) сюди не входить.
/// </remarks>
public sealed partial class CalcSubjectStreamNoLiteralsTests
{
    /// <summary>Файли й каталоги коду потоків.</summary>
    private static readonly string[] StreamCode =
    [
        "src/Ecr.Application/Calculations/Subjects/CalcSubjectSync",
        "src/Ecr.Application/Ports/IExternalEventIdSource.cs",
        "src/Ecr.Application/Ports/ICalcSubjectRowSource.cs",
        "src/Ecr.Application/Ports/ICalcSubjectStreamAdminStore.cs",
        "src/Ecr.Adapters.PiAf/PiSqlClientTable.cs",
        "src/Ecr.Domain/Entities/Calculations/CalcSubjectStreamParts.cs",
        "src/Ecr.Infrastructure/Persistence/CalcSubjectSyncStore.cs",
        "src/Ecr.Infrastructure/Persistence/CalcSubjectStreamAdminStore.cs",
        "src/Ecr.Infrastructure/Jobs/CalcSubjectSyncJob.cs",
    ];

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    public void Код_потоків_не_містить_імен_конкретних_потоків()
    {
        // ⛔ Самоперевірка першою: регулярка, що перестала бачити імена, дала б зелене ні про що.
        Assert.Equal(7, Forbidden().Count("FLERT TOX tox Form_301 Train FlareEventFull A0010"));
        Assert.Empty(Forbidden().Matches("constraint training Formula_30 TOXIC A00100 trainee"));

        var files = StreamCode
            .SelectMany(p =>
            {
                var full = Path.Combine(SourceTree.Root, p);
                return Directory.Exists(full) ? Directory.GetFiles(full, "*.cs", SearchOption.AllDirectories) : [full];
            })
            .ToList();
        Assert.True(files.Count >= StreamCode.Length, "Файлів потоку поменшало — онови StreamCode.");

        var problems = new List<string>();
        foreach (var file in files)
        {
            Assert.True(File.Exists(file), $"{file} зник — онови StreamCode.");
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                problems.AddRange(Forbidden().Matches(lines[i])
                    .Select(m => $"{Path.GetRelativePath(SourceTree.Root, file)}:{i + 1}: {m.Value}"));
            }
        }

        Assert.True(problems.Count == 0,
            "Імʼя конкретного потоку в коді потоків — винеси в конфігурацію (calc.CalcSubject*):" + Environment.NewLine
            + string.Join(Environment.NewLine, problems));
    }

    [GeneratedRegex(@"FLERT|\bTOX\b|\bForm_30\d\b|\bTrain\b|FlareEventFull|\bA0010\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Forbidden();
}
