using System.Text.RegularExpressions;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// A parameter of raw SQL that is compared with a <c>varchar</c> column goes as <c>varchar</c>. A string goes as <c>nvarchar</c>, the
/// column is converted then, and on a SQL collation (<c>SQL_Latin1_General_CP1_CI_AS</c>, databases created without COLLATE) its
/// index cannot be sought: it is scanned, and <c>FORCESEEK</c> is refused with 8622. On the reference collation nothing shows.
/// </summary>
/// <remarks>
/// The columns are taken from the model and from the <c>CREATE TABLE</c> of <c>Sql/*.sql</c>. Found: <c>Column = @p</c>, <c>&lt;&gt;</c>,
/// <c>LIKE</c> and <c>IN (@a, @b)</c> in SQL that names the table, and the same with an interpolated value of <c>SqlQuery</c>,
/// <c>ExecuteSql</c> and <c>FromSql</c>. Not found: a parameter whose name is built, a comparison inside a procedure, and a value
/// that is only stored. LINQ needs no check: the model knows the type.
/// </remarks>
[Trait("Category", "LaneGuard")]
public sealed partial class VarcharParameterGuardTests
{
    /// <summary>A column that is not Unicode.</summary>
    public sealed record VarcharColumn(string Schema, string Table, string Name);

    /// <summary>A comparison of such a column with a value from the code.</summary>
    private sealed record Comparison(int Line, string Column, string Value, bool Typed);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void A_parameter_compared_with_a_varchar_column_goes_as_varchar()
    {
        var columns = Columns();
        var found = SourceTree.Production()
            .SelectMany(f => Scan(f.Text, columns).Select(c => (f.Path, Comparison: c)))
            .ToList();

        // The scanner sees the job queue: with nothing found it would be green for ever.
        Assert.True(found.Count(f => f.Comparison is { Column: "Lane", Typed: true }) >= 5, $"{found.Count} comparisons found");

        var offenders = found.Where(f => !f.Comparison.Typed)
            .Select(f => $"  {f.Path}:{f.Comparison.Line}: {f.Comparison.Column} and {f.Comparison.Value}")
            .ToList();
        Assert.True(
            offenders.Count == 0,
            "The column is varchar and the parameter goes as nvarchar: on a SQL collation the index is scanned, or the statement"
            + " is refused (8622). Give the type: new SqlParameter(\"@p\", SqlDbType.VarChar, length) { Value = ... }:\n"
            + string.Join("\n", offenders));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_columns_come_from_the_model_and_from_the_scripts()
    {
        var columns = Columns();

        Assert.Contains(new VarcharColumn("itg", "JobProgress", "Lane"), columns);
        Assert.Contains(new VarcharColumn("sec", "UserPreference", "Key"), columns);
        Assert.Contains(new VarcharColumn("rpt", "ViewFingerprint", "Kind"), columns);
        Assert.DoesNotContain(new VarcharColumn("itg", "JobProgress", "TargetKey"), columns);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("new SqlParameter(\"@kind\", kind)", false)]
    [InlineData("new SqlParameter(\"@kind\", SqlDbType.NVarChar, 40)", false)]
    [InlineData("command.Parameters.AddWithValue(\"@kind\", kind)", false)]
    [InlineData("new SqlParameter(\"@kind\", SqlDbType.VarChar, 40)", true)]
    [InlineData("p.Add(\"@kind\", System.Data.SqlDbType.VarChar, 40)", true)]
    public void A_parameter_is_judged_by_its_type(string parameter, bool typed)
    {
        // The statement of the first version of the recalculation outbox: refused on the collation of the stand.
        var code = Quoted("private const string Sql = ", """
            INSERT INTO itg.Sample (Kind, DedupKey)
            SELECT @kind, n.k FROM OPENJSON(@parts) WITH (k nvarchar(200)) AS n
            WHERE NOT EXISTS (SELECT 1 FROM itg.Sample AS t WITH (FORCESEEK) WHERE t.Kind = @kind AND t.DedupKey = n.k)
            """) + "\n" + parameter + ";";

        var found = Assert.Single(Scan(code, Sample));

        Assert.Equal(("Kind", "@kind", typed), (found.Column, found.Value, found.Typed));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("db.Database.SqlQuery<int>($", "SELECT 1 FROM itg.Sample WHERE Kind = {kind}", false)]
    [InlineData("db.Database.ExecuteSqlAsync($", "DELETE FROM itg.Sample WHERE [Kind] = {kind}", false)]
    [InlineData("db.Database.SqlQuery<int>($", "SELECT 1 FROM itg.Sample WHERE Kind = {VarChar(kind)}", true)]
    public void An_interpolated_value_is_a_parameter_too(string call, string sql, bool typed)
    {
        var code = Quoted(call, sql) + ");\nprivate static SqlParameter VarChar(string v) => new(\"@v\", SqlDbType.VarChar, 40) { Value = v };";

        Assert.Equal(typed, Assert.Single(Scan(code, Sample)).Typed);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("db.Database.SqlQueryRaw<int>($", "SELECT 1 FROM itg.Sample WHERE Kind = {Literal}")]
    [InlineData("db.Database.SqlQuery<int>($", "SELECT 1 FROM itg.Other WHERE Kind = {kind}")]
    [InlineData("const string Sql = ", "SELECT 1 FROM itg.Sample WHERE Kind = 'V'")]
    public void Text_of_the_program_and_other_tables_are_not_judged(string call, string sql)
        => Assert.Empty(Scan(Quoted(call, sql) + ");", Sample));

    private static readonly VarcharColumn[] Sample = [new("itg", "Sample", "Kind")];

    /// <summary>A raw string literal around the SQL, as the code writes it.</summary>
    private static string Quoted(string before, string sql) => $"{before}\"\"\"\n{sql}\n\"\"\"";

    private static HashSet<VarcharColumn> Columns()
    {
        using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer("Server=(guard-does-not-connect);Database=Ecr;Trusted_Connection=True")
            .Options);

        var columns = new HashSet<VarcharColumn>();
        foreach (var entity in db.Model.GetEntityTypes().Where(e => e.GetTableName() is not null))
        {
            var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
            columns.UnionWith(entity.GetProperties()
                .Where(p => NotUnicode().IsMatch(p.GetColumnType(table) ?? string.Empty))
                .Select(p => new VarcharColumn(entity.GetSchema() ?? "dbo", entity.GetTableName()!, p.GetColumnName(table)!)));
        }

        foreach (var file in Directory.EnumerateFiles(
                     Path.Combine(SourceTree.Root, "src", "Ecr.Infrastructure", "Persistence", "Sql"), "*.sql", SearchOption.AllDirectories))
        {
            foreach (Match table in CreateTable().Matches(File.ReadAllText(file)))
            {
                columns.UnionWith(ScriptColumn().Matches(table.Groups["body"].Value)
                    .Select(c => new VarcharColumn(table.Groups["schema"].Value, table.Groups["table"].Value, c.Groups["name"].Value)));
            }
        }

        return columns;
    }

    private static List<Comparison> Scan(string code, IReadOnlyCollection<VarcharColumn> columns)
    {
        var text = code.ReplaceLineEndings("\n");
        var literals = RawLiteral().Matches(text).Select(m => (Start: m.Index, End: m.Index + m.Length)).ToList();
        var found = new List<Comparison>();
        foreach (var column in columns)
        {
            var table = new Regex($@"\b{column.Schema}\.\[?{column.Table}\b", RegexOptions.CultureInvariant);
            if (!table.IsMatch(text))
            {
                continue;
            }

            var comparison = $@"(?<![\w@])\[?{column.Name}\]?\s*(?:=|<>|\bLIKE\b|\bIN\s*\()\s*(?<value>@\w+(?:\s*,\s*@\w+)*|\{{[^{{}}]+\}})";
            foreach (Match match in Regex.Matches(text, comparison, RegexOptions.CultureInvariant))
            {
                // The statement: the raw literal around it, or the lines around it when it is put together of short ones.
                var literal = literals.Find(l => l.Start < match.Index && match.Index < l.End);
                var statement = literal != default
                    ? text[literal.Start..literal.End]
                    : text[Math.Max(0, match.Index - 1500)..Math.Min(text.Length, match.Index + 1500)];
                if (!table.IsMatch(statement))
                {
                    continue;
                }

                var line = text.AsSpan(0, match.Index).Count('\n') + 1;
                var value = match.Groups["value"].Value;
                if (value[0] == '@')
                {
                    found.AddRange(ParameterName().Matches(value).Select(p => new Comparison(line, column.Name, p.Value, IsVarchar(text, p.Value))));
                }
                else if (Interpolates(text, literal != default ? literal.Start : text.LastIndexOf('"', match.Index)))
                {
                    found.Add(new Comparison(line, column.Name, value, IsVarcharValue(text, value)));
                }
            }
        }

        return found;
    }

    /// <summary>Every place of the file that gives the parameter gives it a type that is not Unicode, and there is one.</summary>
    private static bool IsVarchar(string text, string parameter)
    {
        var given = Regex.Matches(text, $@"""{parameter}""\s*,\s*(?<type>(?:System\.Data\.)?SqlDbType\.(?:Var)?Char\b)?", RegexOptions.CultureInvariant);
        return given.Count > 0 && given.All(g => g.Groups["type"].Success);
    }

    /// <summary>The value is a parameter made with the type: in place, or by a method of the file.</summary>
    private static bool IsVarcharValue(string text, string value)
        => value.Contains("SqlDbType.VarChar", StringComparison.Ordinal)
           || (CalledMethod().Match(value) is { Success: true } call
               && Regex.IsMatch(
                   text, $@"\bSqlParameter {call.Groups["name"].Value}\([^)]*\)\s*(?:=>|\{{\s*return)\s*new\b[^;]*SqlDbType\.VarChar", RegexOptions.CultureInvariant));

    /// <summary>The literal is the text of a method that turns its interpolated values into parameters.</summary>
    private static bool Interpolates(string text, int literalStart)
        => literalStart > 0 && InterpolatingCall().IsMatch(text[Math.Max(0, literalStart - 200)..literalStart]);

    [GeneratedRegex(@"^(?:var)?char\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotUnicode();

    [GeneratedRegex(@"\bCREATE TABLE \[?(?<schema>\w+)\]?\.\[?(?<table>\w+)\]?\s*\((?<body>.*?)\n?\)\s*(?:;|ON\b|\nGO\b|$)", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex CreateTable();

    [GeneratedRegex(@"(?:^|,|\()\s*\[?(?<name>\w+)\]?\s+(?:var)?char\s*\(", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScriptColumn();

    [GeneratedRegex(@"\$*(?<q>""{3,}).*?\k<q>", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex RawLiteral();

    [GeneratedRegex(@"@\w+", RegexOptions.CultureInvariant)]
    private static partial Regex ParameterName();

    [GeneratedRegex(@"^\{(?<name>\w+)\(", RegexOptions.CultureInvariant)]
    private static partial Regex CalledMethod();

    [GeneratedRegex(@"\b(?:SqlQuery|ExecuteSql(?:Interpolated)?(?:Async)?|FromSql(?:Interpolated)?)(?:<[^>]*>)?\(\s*\$*$", RegexOptions.CultureInvariant)]
    private static partial Regex InterpolatingCall();
}
