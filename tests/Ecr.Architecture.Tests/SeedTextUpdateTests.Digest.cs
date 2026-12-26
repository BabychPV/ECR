using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>Texts of the digest of failures whose parameters changed.</summary>
public sealed partial class SeedTextUpdateTests
{
    /// <summary>
    /// The digest fills <c>{count}</c>; a catalogue that keeps the older text shows the person the braces of <c>{shown}</c>. A new value in
    /// the catalogue reaches an installed database only with a row "old, new".
    /// </summary>
    /// <remarks>Red before the fix: the text moved to another file and got no such row.</remarks>
    [Theory]
    [InlineData("en", "Only the first {shown} are listed here, there were more. The full list is on the Jobs page.")]
    [InlineData("ru", "\u0417\u0434\u0435\u0441\u044c")]
    [InlineData("kz", "\u041c\u04b1\u043d\u0434\u0430")]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_line_about_a_shortened_digest_reaches_an_installed_catalogue(string lang, string oldBeginsWith)
    {
        const string key = "notifications.digest.more";
        Assert.Contains("{count}", CatalogRows(SeedSql.Text)[(key, lang)], StringComparison.Ordinal);

        Assert.True(
            UpdateRows(SeedSql.Text).Exists(u =>
                u.Key == key && u.Lang == lang && u.Old.StartsWith(oldBeginsWith, StringComparison.Ordinal)
                && u.Old.Contains("{shown}", StringComparison.Ordinal)),
            $"{key} ({lang}): no row replaces the text with {{shown}} in an installed catalogue.");
    }
}
