// tests/Ecr.Infrastructure.Tests/Persistence/PermitFieldRoleTests.ReportLock.cs
using System.Data.Common;
using Ecr.Application.Errors;
using Ecr.Application.Permits.Dto;
using Ecr.Domain.Entities.Calculations;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>Third reading of 24.12 (A1): the approved months are locked only when a permit window differs, and are read after that.</summary>
public sealed partial class PermitFieldRoleTests
{
    /// <summary>
    /// March is open when the publication starts and is approved by somebody else after the windows were read. Mutation: read the approved
    /// months before the windows - the approval is missed and the type is published.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Month_approved_while_the_windows_are_compared_is_still_seen()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        var (subject, rowVersion) = await DraftThatMovesTheEndDateAsync(h, new DateOnly(2026, 2, 15));
        await SetMonthsAsync(subject, CalcSubjectPeriodStatus.Open);

        var reads = new WindowReads(atSecondRead: () => SetMonthsAsync(subject, CalcSubjectPeriodStatus.Approved));
        await using var publish = await PermitHarness.CreateAsync(sql, h.Permissions, h.UserId, reads);
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => publish.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("the end date moves", rowVersion), default));

        Assert.Equal("err.ECR-PRM-0422.headerRoleApprovedMonths", refused.Details!["messageKey"]);
        Assert.Equal((2, 1), (reads.Windows, reads.Months));
    }

    /// <summary>No permit has an end date, so no window differs: the approved months are neither read nor locked.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Move_that_changes_no_window_locks_no_month()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        var (_, rowVersion) = await DraftThatMovesTheEndDateAsync(h, actualEnd: null);

        var reads = new WindowReads(atSecondRead: null);
        await using var publish = await PermitHarness.CreateAsync(sql, h.Permissions, h.UserId, reads);
        await publish.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("no window changes", rowVersion), default);

        Assert.Equal((2, 0), (reads.Windows, reads.Months));
        Assert.Contains("Extended=permit.actualEnd", await StoredHeaderAsync());
    }

    /// <summary>An active permit for 2026, a stream with March approved, and a draft of the type that gives the role of the end date to a new field.</summary>
    private async Task<(int Subject, string RowVersion)> DraftThatMovesTheEndDateAsync(PermitHarness h, DateOnly? actualEnd)
    {
        await PublishWithExtendedAsync(h);
        await using var create = await h.NextRequestAsync();
        var permit = await create.CreatePermit.HandleAsync(new CreatePermitRequest(TypeCode, "R-1", null, Issued, From, To, Flags), default);
        await using var update = await h.NextRequestAsync();
        await update.UpdatePermit.HandleAsync(
            permit.Id, new UpdatePermitRequest(permit.RowVersion, "R-1", null, Issued, From, To, null, Flags, new Dictionary<string, string?> { ["Extended"] = actualEnd?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) }), default);
        await using var activate = await h.NextRequestAsync();
        await activate.ActivatePermit.HandleAsync(permit.Id, default);
        var subject = await StreamAsync((await h.Get.HandleAsync(TypeCode, default)).HeaderFields.Single(f => f.SystemRole == "report.form300").Code);

        await using var open = await h.NextRequestAsync();
        var opened = await open.OpenVersion.HandleAsync(TypeCode, default);
        await using var put = await h.NextRequestAsync();
        var draft = await put.Replace.HandleAsync(
            TypeCode, Request(opened, WithRole(opened.HeaderFields, "permit.actualEnd", "Extended")), default);
        return (subject, draft.RowVersion);
    }

    private async Task SetMonthsAsync(int subject, CalcSubjectPeriodStatus status)
    {
        await using var db = sql.CreateContext();
        await db.CalcSubjectPeriods.Where(p => p.CalcSubjectId == subject).ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, status));
    }

    /// <summary>Counts the reads of the permit windows and of the approved months, and does something right after the second read of the windows.</summary>
    private sealed class WindowReads(Func<Task>? atSecondRead) : DbCommandInterceptor
    {
        public int Windows { get; private set; }

        public int Months { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("calc.CalcSubjectPeriod AS p WITH (HOLDLOCK)", StringComparison.Ordinal))
            {
                Months++;
            }

            if (command.CommandText.Contains("rpt.v_CalcSubjectPermitWindow", StringComparison.Ordinal) && ++Windows == 2 && atSecondRead is not null)
            {
                await atSecondRead();
            }

            return result;
        }
    }
}
