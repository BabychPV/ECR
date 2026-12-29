using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>J07: mentions a person may not read any more do not hide an older one they may.</summary>
public sealed partial class TableDiscussionApiTests
{
    /// <summary>
    /// The table of 61 newer mentions is closed to the person; one older mention stands in an open table. "My mentions" shows it and doesn't
    /// say that there is more: nothing else can be shown.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task An_older_mention_is_shown_behind_sixty_one_that_may_not_be_read()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var now = DateTime.UtcNow;
            await AddMentionsAsync(s.Table1, 1).ConfigureAwait(true);
            await AddMentionsAsync(s.Table2, 61).ConfigureAwait(true);

            async Task AddMentionsAsync(string table, int count)
            {
                List<TableDiscussionMessage> messages =
                    [.. Enumerable.Range(1, count).Select(n => new TableDiscussionMessage(s.DocumentId, table, s.Period, s.Writer.Id, $"{table} {n}", now))];
                db.TableDiscussionMessages.AddRange(messages);
                await db.SaveChangesAsync().ConfigureAwait(false);
                db.TableDiscussionMentions.AddRange(
                    messages.Select(m => new TableDiscussionMention(m.Id, s.Denied.Id, s.DocumentId, table)));
                await db.SaveChangesAsync().ConfigureAwait(false);
            }
        }

        using var app = new EcrApiFactory(sql);
        using var denied = await SignedInAsync(app, s.Denied.UserName).ConfigureAwait(true);

        using var answer = JsonDocument.Parse(await denied.GetStringAsync(
            new Uri("/api/v1/me/table-discussion-mentions?limit=20", UriKind.Relative)).ConfigureAwait(true));

        var item = Assert.Single(answer.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(s.Table1, item.GetProperty("tableCode").GetString());
        Assert.False(answer.RootElement.TryGetProperty("part", out var part) && part.ValueKind == JsonValueKind.Object);
    }
}
