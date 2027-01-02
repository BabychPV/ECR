using System.Text.RegularExpressions;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Persistence.Migrations;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The way back as an administrator runs it: a script (<c>dotnet ef migrations script --idempotent</c>). There the statements of one migration share a batch,
/// and a variable declared twice in it stops the script (Msg 134). <c>MigrateAsync</c> sends them one by one and does not notice. No database is needed.
/// </summary>
/// <remarks>Mutation: one name for the variable of all tables in <c>ColumnStatisticsSql.Drop</c> - red, names RG01.</remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
public sealed partial class WayBackScriptTests
{
    [Fact]
    [Trait("Requirement", "F405")]
    public void No_batch_of_the_way_back_declares_a_variable_twice()
    {
        using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer("Server=none;Database=none").Options);
        var migrator = db.GetService<IMigrator>();
        var names = db.Database.GetMigrations().ToList();
        Assert.True(names.Count > 1, "No migrations were found.");

        var script = migrator.GenerateScript(names[^1], Migration.InitialDatabase, MigrationsSqlGenerationOptions.Idempotent);
        Assert.All(names, n => Assert.Contains(n, script, StringComparison.Ordinal));

        var twice = Batches(script).SelectMany(b => DeclaredTwice(b).Select(v => $"{names.Find(n => b.Contains(n, StringComparison.Ordinal))}: {v}")).ToList();
        Assert.True(twice.Count == 0, string.Join("; ", twice));
    }

    [Fact]
    [Trait("Requirement", "F405")]
    public void The_variable_has_a_safe_name_of_its_own_that_the_server_takes()
    {
        var longOnes = Enumerable.Range(1, 2).Select(i => ColumnStatisticsSql.Variable("dic.RegistryEntry", new string('C', 120) + i)).ToList();
        string[] all = [.. longOnes, ColumnStatisticsSql.Variable("dic.RegistryEntry", "RowVer"), ColumnStatisticsSql.Variable("dic.RegistryEntry", "A", "B c")];

        Assert.Equal(all.Length, all.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(all, n => Assert.Matches("^@[A-Za-z0-9_]{1,127}$", n));
        Assert.All(longOnes, n => Assert.Equal(128, n.Length));
    }

    /// <summary>The search itself: names in any case, several in one statement; other batches, texts and comments do not count.</summary>
    [Theory]
    [InlineData("DECLARE @a int = 1;\nDECLARE @A int;", "@A")]
    [InlineData("DECLARE @a int, @b nvarchar(10) = N'x';\nBEGIN DECLARE @b int END", "@b")]
    [InlineData("DECLARE @a int;\nGO\nDECLARE @a int;", null)]
    [InlineData("DECLARE @a int;\n-- DECLARE @a int;\nEXEC(N'DECLARE @a int; SELECT ''x'', @a');\nEXEC p N'', @a;", null)]
    public void The_search_sees_a_variable_declared_twice(string script, string? expected)
        => Assert.Equal(expected is null ? [] : [expected], Batches(script).SelectMany(DeclaredTwice));

    private static string[] Batches(string script) => BatchEnd().Split(script.ReplaceLineEndings("\n"));

    private static IEnumerable<string> DeclaredTwice(string batch)
        => Declaration().Matches(TextOrComment().Replace(batch, " '' ")).SelectMany(d => Name().Matches(d.Value)).Select(n => n.Groups[1].Value)
            .GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Last());

    [GeneratedRegex(@"--[^\n]*|/\*.*?\*/|'(?:[^']|'')*'|\[[^\]]*\]", RegexOptions.Singleline)]
    private static partial Regex TextOrComment();

    [GeneratedRegex(@"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex BatchEnd();

    [GeneratedRegex(@"\bDECLARE\b[^;]*?(?=;|\bDECLARE\b|\z)", RegexOptions.IgnoreCase)]
    private static partial Regex Declaration();

    /// <summary>A name with its type after it: the first of the statement, or one after a comma.</summary>
    [GeneratedRegex(@"(?:\bDECLARE|,)\s*(@\w+)\s+(?:AS\s+)?[a-z]", RegexOptions.IgnoreCase)]
    private static partial Regex Name();
}
