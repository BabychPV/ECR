// tests/Ecr.Architecture.Tests/SheetMonthStateSingleSourceTests.cs
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// ✎ P-1204-ISSUES-ONE-SOURCE AC-4 (квіз людини 04.12, Q4 «сторож»): відповідь «чи свіжі результати методологій місяця й що
/// з цього бачать знахідки» має ОДНЕ джерело — <c>SheetMonthState</c>. Свіжість (<c>GetCalculationFreshness*</c>), читання
/// збереженої перевірки (<c>IValidationResultStore.GetLatestAsync</c>) і класифікацію застарілих місяців
/// (<c>DocumentStaleMonths.ClassifyAsync</c>) кличе лише він; новий шлях повз нього — червоний CI.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Доти чотири споживачі (подання, чип, збережена перевірка, Issues) відповідали кожен по-своєму, і live doc 96 202601
/// показав «застаріло» в поданні й «свіжо» в Issues. Перелік закритий в обидва боки: файл, що більше не кличе, теж червоний.
/// </para>
/// <para>
/// Мутаційний доказ (локально, виконано): у <c>GetCalculationResultsHandler</c> повернути прямий виклик
/// <c>methodologies.GetCalculationFreshnessAsync(...)</c> — червоніє <see cref="Свіжість_і_збережена_перевірка_лише_через_SheetMonthState"/>.
/// </para>
/// </remarks>
public sealed partial class SheetMonthStateSingleSourceTests
{
    /// <summary>Хто має право кликати і чому.</summary>
    private static readonly Dictionary<string, string> Allowed = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Application/Documents/Issues/SheetMonthState.cs"] = "єдине джерело",
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Requirement", "P-1204-ISSUES-ONE-SOURCE")]
    public void Свіжість_і_збережена_перевірка_лише_через_SheetMonthState()
    {
        var callers = SourceTree.Production()
            .Where(f => f.CodeLines().Any(l => Call().IsMatch(l.Text)))
            .Select(f => f.Path)
            .ToHashSet(StringComparer.Ordinal);

        var outside = callers.Where(p => !Allowed.ContainsKey(p)).Order(StringComparer.Ordinal).ToList();
        Assert.True(
            outside.Count == 0,
            "Свіжість результатів / збережену перевірку / класифікацію застарілих місяців кличе не SheetMonthState: "
            + string.Join(", ", outside) + ". Ідіть через SheetMonthState (P-1204-ISSUES-ONE-SOURCE).");

        var rotten = Allowed.Keys.Where(p => !callers.Contains(p)).Order(StringComparer.Ordinal).ToList();
        Assert.True(rotten.Count == 0, "Перелік гниє — файл більше не кличе, приберіть його: " + string.Join(", ", rotten));
    }

    [GeneratedRegex(@"\.(GetCalculationFreshnessAsync|GetCalculationFreshnessManyAsync|GetLatestAsync|ClassifyAsync)\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex Call();
}
