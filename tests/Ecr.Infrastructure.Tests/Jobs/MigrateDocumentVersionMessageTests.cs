// tests/Ecr.Infrastructure.Tests/Jobs/MigrateDocumentVersionMessageTests.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F183: the result of a move names the columns with typed numbers at risk in 400 characters.</summary>
/// <remarks>Mutation: let the codec cut the list - the last code is not one of the template.</remarks>
public sealed class MigrateDocumentVersionMessageTests
{
    private static readonly Dictionary<string, string> Moved = new(StringComparer.Ordinal) { ["version"] = "3", ["documents"] = "12", ["values"] = "3400" };

    [Fact]
    [Trait("Finding", "F183")]
    public void A_list_that_fits_is_named_whole()
    {
        var (key, columns) = Read(["S.T.A", "S.T.B \u2192 S.T.C"]);

        Assert.Equal(("jobs.migrateDoneTyped", "S.T.A, S.T.B \u2192 S.T.C"), (key, columns["columns"]));
    }

    [Fact]
    [Trait("Finding", "F183")]
    public void A_long_list_is_cut_between_two_columns_and_says_how_many_there_are()
    {
        List<string> all = [.. Enumerable.Range(1, 600).Select(n => $"SHEET.TABLE.COLUMN{n}")];

        var (key, columns) = Read(all);

        var shown = columns["columns"].Split(", ");
        Assert.Equal("jobs.migrateDoneTypedMore", key);
        Assert.Equal("600", columns["count"]);
        Assert.True(shown.Length > 5, columns["columns"]);
        Assert.Equal(all.Take(shown.Length), shown);
    }

    /// <summary>No name fits: the message still says how many there are, and its text says where the list is.</summary>
    [Fact]
    [Trait("Finding", "F183")]
    public void A_column_that_does_not_fit_is_not_cut()
    {
        var (key, columns) = Read([new string('A', 380), "S.T.B"]);

        Assert.Equal(("jobs.migrateDoneTypedMore", "2", "\u2014"), (key, columns["count"], columns["columns"]));
    }

    /// <summary>B09: the sentence about the mappings stands before the list and takes its place from the same 400 characters.</summary>
    [Fact]
    [Trait("Finding", "B09")]
    public void The_mappings_of_the_sources_stand_before_the_list_and_fit_with_it()
    {
        var mappings = new Dictionary<string, string>(StringComparer.Ordinal) { ["mappingsRemapped"] = "12", ["mappingsPaused"] = "3" };

        var message = MigrateDocumentVersionJob.TypedMessage(Moved, [.. Enumerable.Range(1, 600).Select(n => $"SHEET.TABLE.COLUMN{n}")], mappings);

        Assert.True(message.Length <= JobProgressMessageCodec.MaxEncodedLength, $"{message.Length}");
        Assert.True(JobProgressMessageCodec.TryDecode(message, out var envelope), message);
        Assert.Equal(("jobs.migrateMappings", "3"), (envelope.Key, envelope.Params!["mappingsPaused"]));
        Assert.Equal(("jobs.migrateDoneTypedMore", "600"), (envelope.Inner!.Key, envelope.Inner.Params!["count"]));
        Assert.StartsWith("SHEET.TABLE.COLUMN1", envelope.Inner.Params["columns"], StringComparison.Ordinal);
    }

    private static (string Key, IReadOnlyDictionary<string, string> Params) Read(IReadOnlyList<string> columns)
    {
        var message = MigrateDocumentVersionJob.TypedMessage(Moved, columns);

        Assert.True(message.Length <= JobProgressMessageCodec.MaxEncodedLength, $"{message.Length}");
        Assert.True(JobProgressMessageCodec.TryDecode(message, out var envelope), message);
        return (envelope.Key, envelope.Params!);
    }
}
