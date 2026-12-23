using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// R4: a set of approved bindings is found by the hash of its content, so everybody who writes sets must build the hash the
/// same way. The restore of a year and the script for old approvals cannot call C#; they hold a copy of the statement.
/// </summary>
/// <remarks>Mutation: change one character of the hash in <c>03-archive-proc.sql</c> or in the script - red.</remarks>
public sealed class ApprovedBindingSetSqlTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("src/Ecr.Infrastructure/Persistence/Sql/03-archive-proc.sql")]
    [InlineData("tools/approved-content/Freeze-ApprovedBindings.sql")]
    public void Copies_of_the_statement_are_the_same(string path)
    {
        var file = Lines(File.ReadAllText(Path.Combine(Root(), path)));

        foreach (var part in new[] { ApprovedBindingSetSql.Declare, ApprovedBindingSetSql.Save })
        {
            var expected = Lines(part);
            var start = file.IndexOf(expected[0]);
            Assert.True(start >= 0, $"{path} does not contain \"{expected[0]}\".");
            Assert.Equal(expected, file.Skip(start).Take(expected.Count));
        }
    }

    /// <summary>EF reads a brace in raw SQL as a parameter: one in the text fails every version migration, not only those with approvals.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData(ApprovedBindingSetSql.Capture)]
    [InlineData(ApprovedBindingSetSql.CountMissing)]
    [InlineData(ApprovedBindingSetSql.Translate)]
    public void The_statements_have_no_brace(string statement)
        => Assert.DoesNotContain(statement, c => c is '{' or '}');

    private static List<string> Lines(string text)
        => [.. text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)];

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Ecr.sln was not found.");
    }
}
