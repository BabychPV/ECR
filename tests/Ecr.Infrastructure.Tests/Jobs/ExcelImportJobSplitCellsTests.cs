// tests/Ecr.Infrastructure.Tests/Jobs/ExcelImportJobSplitCellsTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-import-split-month: the result of a background import says that some cells stayed out. The list in the browser is gone after a
/// reload, and «Applied cells: N» alone looks like the whole workbook.
/// </summary>
public sealed class ExcelImportJobSplitCellsTests
{
    private const long DocumentId = 7;
    private const int UserId = 5;

    private readonly IExcelImporter _importer = Substitute.For<IExcelImporter>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IJobProgress _progress = Substitute.For<IJobProgress>();

    public ExcelImportJobSplitCellsTests()
    {
        _user.UserId.Returns(UserId);
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(new AccessProfile
        {
            OwnerScopedProjectIds = new HashSet<int>(),
            CacheKey = "p1", UserId = UserId, SecurityStamp = "s",
            Permissions = new HashSet<string> { ApplyImportHandler.Permission },
            Grants = new Dictionary<string, Domain.Enums.GrantLevel>(),
            Denies = new HashSet<string>(), RoleIds = new HashSet<int>(),
        });
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        _importer.ApplyAsync(DocumentId, "tok", Arg.Any<IReadOnlyList<ImportOverwriteRow>?>(), Arg.Any<CancellationToken>())
            .Returns(new PatchCellsResponse(2_500, new Dictionary<string, string>(), []));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-import-split-month")]
    [InlineData(1)]
    [InlineData(5_000)]
    public async Task The_result_counts_the_cells_left_out_and_names_the_first_within_the_length_of_the_message(int count)
    {
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Water report", ["ru"] = "Отчёт" });
        Left([.. Enumerable.Range(2, count).Select(i => new ImportSplitCell($"R{i}", "M09", 1m, 2m, false, [], "T1", name, ExcelCell: $"C{i}"))]);

        var message = await RunAsync().ConfigureAwait(true);

        Assert.True(message.Length <= JobProgressMessageCodec.MaxEncodedLength, $"{message.Length}");
        Assert.True(JobProgressMessageCodec.TryDecode(message, out var envelope));
        Assert.Equal("jobs.importAppliedPartly", envelope!.Key);
        Assert.Equal("2500", envelope.Params!["cells"]);
        Assert.Equal(count.ToString(System.Globalization.CultureInfo.InvariantCulture), envelope.Params["left"]);
        Assert.StartsWith("Water report C2", envelope.Params["first"], StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-import-split-month")]
    public async Task A_workbook_that_went_in_whole_keeps_its_result()
    {
        Left([]);

        Assert.Contains("jobs.importApplied\"", await RunAsync().ConfigureAwait(true), StringComparison.Ordinal);
    }

    private void Left(IReadOnlyList<ImportSplitCell> cells)
        => _importer.SplitCellsLeftAsync(DocumentId, "tok", Arg.Any<IReadOnlyList<ImportOverwriteRow>?>(), Arg.Any<CancellationToken>()).Returns(cells);

    private async Task<string> RunAsync()
    {
        string? last = null;
        _progress.When(p => p.ReportAsync(100, Arg.Any<string>(), Arg.Any<CancellationToken>())).Do(c => last = c.ArgAt<string>(1));
        await new ExcelImportJob(_importer, new JobActorScope(), _access, _user)
            .ExecuteAsync(new ExcelImportTask(DocumentId, "tok"), _progress, CancellationToken.None).ConfigureAwait(false);
        return last!;
    }
}
