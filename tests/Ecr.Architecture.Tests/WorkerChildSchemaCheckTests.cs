using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// R6-X4/X4-02: дочірній воркер черги (<c>Ecr.Worker --child</c>) звіряє міграції бази зі збіркою
/// ДО <c>host.RunAsync</c> (першої задачі) і з розбіжністю виходить кодом
/// <c>ExitSchemaIncompatible</c>, не беручи задач. Сама звірка — <c>SchemaValidator.MigrationMismatchAsync</c>
/// (інтеграційний тест у <c>SchemaValidatorTests</c>).
/// </summary>
/// <remarks>Тести/мутація — CI, локально не запускались.</remarks>
public sealed class WorkerChildSchemaCheckTests
{
    /// <remarks>
    /// Мутації: прибрати виклик <c>CheckSchemaAsync</c> або перенести його після <c>RunBuiltChildAsync</c> → червоний;
    /// прибрати <c>return ExitSchemaIncompatible</c> → червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Дочірній_звіряє_схему_до_першої_задачі()
    {
        var source = File.ReadAllText(Path.Combine(SourceTree.Root, "src", "Ecr.Worker", "WorkerProgram.cs"));

        var child = source.IndexOf("private static async Task<int> RunChildAsync(", StringComparison.Ordinal);
        Assert.True(child > 0, "RunChildAsync не знайдено");
        var end = source.IndexOf("private static async Task<string?> CheckSchemaAsync(", child, StringComparison.Ordinal);
        Assert.True(end > child, "CheckSchemaAsync не знайдено після RunChildAsync");
        var body = source[child..end];

        var build = body.IndexOf("using var host = builder.Build();", StringComparison.Ordinal);
        var check = body.IndexOf("await CheckSchemaAsync(host.Services", StringComparison.Ordinal);
        var refuse = body.IndexOf("return ExitSchemaIncompatible;", StringComparison.Ordinal);
        // Y6-02: цикл хоста винесено в RunBuiltChildAsync (скидання метрик ДО звільнення хоста).
        var run = body.IndexOf("await RunBuiltChildAsync(host,", StringComparison.Ordinal);

        Assert.True(build > 0 && check > build, "звірки схеми немає після Build()");
        Assert.True(refuse > check && run > refuse, "звірка схеми не стоїть ДО RunBuiltChildAsync з відмовою");

        var helper = source[end..];
        Assert.Contains("SchemaValidator.MigrationMismatchAsync(", helper, StringComparison.Ordinal);
        Assert.Contains("SchemaValidator.SchemaReleaseMismatchAsync(", helper, StringComparison.Ordinal);
        Assert.Contains("catch (DbException", helper, StringComparison.Ordinal);
    }

    /// <summary>The services start side by side: the worker moves misplaced manual marks itself, before its first job.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_child_moves_manual_marks_before_its_first_job()
    {
        var source = File.ReadAllText(Path.Combine(SourceTree.Root, "src", "Ecr.Worker", "WorkerProgram.cs"));
        var schema = source.IndexOf("return ExitSchemaIncompatible;", StringComparison.Ordinal);
        var move = source.IndexOf("await MoveManualMarksAsync(host.Services", StringComparison.Ordinal);
        var refuse = source.IndexOf("return ExitManualMarksNotMoved;", StringComparison.Ordinal);
        var run = source.IndexOf("await RunBuiltChildAsync(host,", StringComparison.Ordinal);

        Assert.True(schema > 0 && move > schema && refuse > move && run > refuse);
        Assert.Contains("new OverrideMarkOwnerRepair(", source, StringComparison.Ordinal);
    }
}
