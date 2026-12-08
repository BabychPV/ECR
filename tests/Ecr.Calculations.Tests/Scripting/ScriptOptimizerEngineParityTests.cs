using System.Globalization;
using System.Text;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Scripting.Optimization;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// ✎ ms-script-optimize (AC-2/AC-3): вихідний і оптимізований текст виконує той самий рушій продукту на 1200 випадкових рядках
/// (порожні, нулі, від'ємні, межові, невідомі значення, відсутні аргументи) — результат побітно той самий: значення <c>decimal</c>
/// з масштабом, відсутні аргументи, помилка кроку, відхилення рядка з текстом умови, кроки трейсу (крім нових <c>Shared*</c>).
/// </summary>
/// <remarks>
/// Мутація: <see cref="ScriptOptimizerMutation.ConstInlineAltersNumber"/> (вбудоване число відрізняється від константи) —
/// червоніє <see cref="Порівняння_ловить_навмисну_ваду_правила"/>, тобто перевірка справді розрізняє результати.
/// </remarks>
public sealed class ScriptOptimizerEngineParityTests
{
    private const string Text = """
        rows from T1
            where (row.S == "RUN" && row.F == "LPG")
               || (row.S == "RUN" && row.F == "DIESEL")
               || (row.S == "RUN" && row.F == "GAS");

        const k1_CategorySelection_ = "Mangistau";
        const k2_CategorySelection_ = "LPG";
        const k3_Factor_ : one = 1000.0;
        const k4_Shift_ : one = -0.50;
        const Unused_ : one = 7;
        const EF_ : one = { LPG: 0.25, DIESEL: 0.5, DieselMang: 0.125 };

        var Category = row.Region == k1_CategorySelection_ ? (row.F == k2_CategorySelection_ ? "LPG" : "DieselMang") : row.F == k2_CategorySelection_ ? "LPG" : "DIESEL";
        reject when !(Category in ("LPG", "DIESEL", "DieselMang"));
        output A : t = EF_[Category] * row.V / k3_Factor_ + k4_Shift_;
        output B : t = CONTAINS(row.Name, "x") ? EF_[Category] * row.V / row.W : 0;
        output C : t = CONTAINS(row.Name, "x") ? row.V * k3_Factor_ : 2;
        output D : t = StripSpaces(row.Name) == "ab" ? row.V : (StripSpaces(row.Name) == "cd" ? row.W : 0);
        """;

    private static readonly string?[] Texts = [null, "", " ", "x", "ax b", "ab", " cd ", "CD", "LPG", "DIESEL", "GAS", "Mangistau", "zz"];

    private static readonly decimal?[] Numbers = [null, 0m, 1m, -1m, 0.5m, -0.000001m, 1000m, 1234567.891m, 0.0000000001m, 99999999999m, 2.50m];

    private static List<CalculationArgument[]> Rows(int count)
    {
        var random = new Random(20261208);
        var rows = new List<CalculationArgument[]>();
        for (var i = 0; i < count; i++)
        {
            var row = new List<CalculationArgument>();
            foreach (var code in new[] { "S", "F", "Region", "Name" })
            {
                if (random.Next(10) > 0)
                {
                    row.Add(new CalculationArgument(code, null, Texts[random.Next(Texts.Length)], null));
                }
            }

            foreach (var code in new[] { "V", "W" })
            {
                if (random.Next(10) > 0)
                {
                    row.Add(new CalculationArgument(code, Numbers[random.Next(Numbers.Length)], null, null));
                }
            }

            rows.Add([.. row]);
        }

        return rows;
    }

    private static string Describe(object outcome)
    {
        var sb = new StringBuilder();
        switch (outcome)
        {
            case CalculationOutput o:
                foreach (var v in o.Values)
                {
                    sb.Append(v.OutputCode).Append('@').Append(v.SubstanceEntryId).Append('=').Append(v.Value.ToString(CultureInfo.InvariantCulture))
                        .Append('[').Append(string.Join(',', decimal.GetBits(v.Value))).Append("] u").Append(v.UnitId).Append(' ').Append(v.Kind).Append('\n');
                }

                sb.Append("missing ").Append(string.Join(',', o.MissingArguments ?? [])).Append('\n');
                sb.Append("error ").Append(o.StepError).Append('\n');
                foreach (var step in o.Trace.Where(s => !s.StepCode.StartsWith("Shared", StringComparison.Ordinal)))
                {
                    sb.Append(step.StepCode).Append('|').Append(step.Value?.ToString(CultureInfo.InvariantCulture)).Append('|').Append(step.Masked)
                        .Append('|').Append(TraceOutcome(step.TraceJson)).Append('|').Append(TraceOutcome(step.Detail)).Append('\n');
                }

                break;
            case DomainException d:
                sb.Append(d.ErrorCode).Append(' ').Append(d.Message);
                foreach (var (k, v) in (d.Details ?? new Dictionary<string, object?>()).AsEnumerable().OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    sb.Append(" |").Append(k).Append('=').Append(Convert.ToString(v, CultureInfo.InvariantCulture));
                }

                break;
        }

        return sb.ToString();
    }

    /// <summary>Результат кроку з трейсу (без тексту виразу й переліку входів — це опис тексту, не результату).</summary>
    private static string TraceOutcome(string? traceJson)
    {
        if (traceJson is null || !traceJson.StartsWith('{'))
        {
            return traceJson ?? "-";
        }

        using var json = System.Text.Json.JsonDocument.Parse(traceJson);
        var root = json.RootElement;
        string Field(string name) => root.TryGetProperty(name, out var v) ? v.GetRawText() : "~";
        return Field("result") + "/" + Field("unit") + "/" + Field("masked") + "/" + Field("error");
    }

    private static async Task<object> Run(ScriptStand stand, CalculationArgument[] row)
    {
        try
        {
            return await stand.RunArgumentsAsync(row);
        }
        catch (DomainException error)
        {
            return error;
        }
    }

    private static async Task<(int Differences, int WithValues, int Rejected)> CompareAsync(NumericMode mode, ScriptOptimizerMutation mutation)
    {
        var compiled = Ecr.Scripting.ScriptCompiler.Compile(Text, new Ecr.Scripting.ScriptCompileOptions(mode, false));
        Assert.True(compiled.Diagnostics.Count == 0, string.Join("; ", compiled.Diagnostics.Select(d => d.Code)));
        var optimized = ScriptOptimizer.Optimize(Text, new ScriptOptimizeOptions(mode, Mutation: mutation));
        Assert.True(optimized.Changed, optimized.Refused);
        var oldStand = new ScriptStand(Text, mode);
        oldStand.AddTable("T1");
        var newStand = new ScriptStand(optimized.Text, mode);
        newStand.AddTable("T1");
        int differences = 0, withValues = 0, rejected = 0;
        foreach (var row in Rows(1200))
        {
            var a = await Run(oldStand, row);
            var b = await Run(newStand, row);
            if (Describe(a) != Describe(b))
            {
                differences++;
            }

            withValues += a is CalculationOutput { Values.Count: > 0 } ? 1 : 0;
            rejected += a is DomainException ? 1 : 0;
        }

        return (differences, withValues, rejected);
    }

    /// <summary>1200 випадкових рядків у Legacy і Strict: оптимізований текст дає побітно той самий результат.</summary>
    [Theory]
    [InlineData(NumericMode.Legacy)]
    [InlineData(NumericMode.Strict)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Оптимізований_текст_рахує_побітно_те_саме(NumericMode mode)
    {
        var (differences, withValues, rejected) = await CompareAsync(mode, ScriptOptimizerMutation.None);

        // Контроль: набір справді проходить і гілку значень, і відхилення рядка.
        Assert.True(withValues > 100, $"рядків зі значеннями лише {withValues}");
        Assert.True(rejected > 10, $"відхилених рядків лише {rejected}");
        Assert.Equal(0, differences);
    }

    /// <summary>Перевірка чутлива: правило з навмисною вадою (інше число при вбудовуванні) дає розбіжності.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Порівняння_ловить_навмисну_ваду_правила()
    {
        var (differences, _, _) = await CompareAsync(NumericMode.Legacy, ScriptOptimizerMutation.ConstInlineAltersNumber);

        Assert.True(differences > 0);
    }
}
