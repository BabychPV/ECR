using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// A command that enters the order of the journal is counted as the entry it writes. Counted by its preamble it would not be seen by the tests that
/// limit the number of entries.
/// </summary>
public sealed class CommandCategoryTests
{
    private const string Months = "SELECT DocumentId, PeriodKey, ChangedAt FROM @changes";

    private const string Entry = "INSERT INTO aud.CellChange (ChangedAt) SELECT c.ChangedAt FROM @changes AS c;";

    [Fact]
    public void An_entry_of_one_document_is_counted_as_the_entry()
        => Assert.Equal("INSERT aud.CellChange", CommandCategory.Of($"SET NOCOUNT ON;\n{JournalOrder.EnterOne(Months)}\n{Entry}"));

    [Fact]
    public void An_entry_of_several_documents_is_counted_as_the_entry()
        => Assert.Equal("INSERT aud.CellChange", CommandCategory.Of($"SET NOCOUNT ON;\n{JournalOrder.Enter(Months)}\n{Entry}"));

    [Fact]
    public void An_entry_without_the_order_is_counted_as_the_entry()
        => Assert.Equal("INSERT aud.CellChange", CommandCategory.Of($"SET NOCOUNT ON;\n{Entry}"));

    /// <summary>Only the order of the journal is passed over: another command keeps the name of its first statement.</summary>
    [Fact]
    public void A_read_before_an_entry_is_still_a_read()
        => Assert.Equal("SELECT doc.Document", CommandCategory.Of($"SELECT @id = d.Id FROM doc.Document AS d;\n{Entry}"));
}
