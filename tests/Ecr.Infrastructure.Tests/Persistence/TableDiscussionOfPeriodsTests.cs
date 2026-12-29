using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// A chat asked for some of its periods has the revision and the last message of those periods: a message of another period, new, edited or deleted, changes
/// nothing, and one of these periods always does.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "ФВ-6.6")]
public sealed class TableDiscussionOfPeriodsTests(SqlServerFixture sql)
{
    private const int Shown = 209901;
    private const int Other = 209902;
    private static readonly DateTime At = new(2099, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(null)]
    [InlineData("S")]
    public async Task The_numbers_of_a_part_of_a_chat_are_of_its_periods(string? sheet)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(columnCount: 1, rowCount: 1);
        await using var db = builder.CreateContext();
        var author = new User($"tdp_{Guid.NewGuid():N}"[..20], "Person", AuthProvider.Local);
        author.SetPassword("hash-for-test");
        db.Users.Add(author);
        await db.SaveChangesAsync();
        var store = new TableDiscussionStore(db);
        var chat = new TableChatKey("T", sheet);

        async Task<(long Revision, long Last)> NumbersAsync()
        {
            var months = new[] { Shown };
            var summary = sheet is null
                ? await store.SummaryAsync(document.DocumentId, [], new Dictionary<string, IReadOnlyCollection<int>> { ["T"] = months }, author.Id, default)
                : await store.AmbiguousSummaryAsync(
                    document.DocumentId, new Dictionary<TableChatKey, IReadOnlyCollection<int>?> { [chat] = months }, author.Id, default);
            var row = Assert.Single(summary);
            var page = await store.StateOfPeriodsAsync(document.DocumentId, chat, 0, months, default);
            Assert.Equal((row.Revision, row.LastMessageId), (page.Revision, page.LastMessageId));
            return (row.Revision, row.LastMessageId);
        }

        async Task<TableDiscussionMessage> WriteAsync(int month)
        {
            var message = new TableDiscussionMessage(document.DocumentId, "T", month, author.Id, "Text", At, sheetCode: sheet);
            db.TableDiscussionMessages.Add(message);
            await db.SaveChangesAsync();
            return message;
        }

        var first = await WriteAsync(Shown);
        var hidden = await WriteAsync(Other);
        var known = await NumbersAsync();
        Assert.Equal(first.Id, known.Last);

        hidden.Edit("Another", At.AddMinutes(1));
        await db.SaveChangesAsync();
        Assert.Equal(known, await NumbersAsync());
        hidden.SoftDelete(author.Id, At.AddMinutes(2));
        await WriteAsync(Other);
        Assert.Equal(known, await NumbersAsync());

        async Task GrowsAsync()
        {
            await db.SaveChangesAsync();
            var next = await NumbersAsync();
            Assert.True(next.Revision > known.Revision, $"{known.Revision} -> {next.Revision}");
            known = next;
        }

        first.Edit("Second", At.AddMinutes(3));
        await GrowsAsync();
        first.Edit("Third", At.AddMinutes(4));
        await GrowsAsync();
        var last = await WriteAsync(Shown);
        await GrowsAsync();
        Assert.Equal(last.Id, known.Last);
        last.SoftDelete(author.Id, At.AddMinutes(5));
        await GrowsAsync();
        Assert.Equal(last.Id, known.Last);
    }
}
