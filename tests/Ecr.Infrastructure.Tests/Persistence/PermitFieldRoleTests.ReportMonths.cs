// tests/Ecr.Infrastructure.Tests/Persistence/PermitFieldRoleTests.ReportMonths.cs
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Errors;
using Ecr.Application.Permits;
using Ecr.Application.Permits.Dto;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Review of 24.12 (M2): the report of a stream finds the permit of a day through the roles at the moment it is opened. A role that
/// moves to another field changes the reports of past months, so an approved month refuses the move.
/// </summary>
public sealed partial class PermitFieldRoleTests
{
    /// <summary>
    /// The end date moves. With an approved month it is refused and the report stays; with the month reopened it is published, and the
    /// report of the past month names another permit (that is what the refusal protects). Mutation: return no month from
    /// <c>PermitReportMonths.Changed</c> - the first publication goes through and the approved report changes.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Approved_month_keeps_its_permit_when_a_date_of_the_permits_moves()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PermitFixtures.PublishTypeAsync(h, TypeCode);
        await using var create = await h.NextRequestAsync();
        var permit = await create.CreatePermit.HandleAsync(new CreatePermitRequest(TypeCode, "R-1", "North", Issued, From, To, Flags), default);
        await using var update = await h.NextRequestAsync();
        await update.UpdatePermit.HandleAsync(
            permit.Id, new UpdatePermitRequest(permit.RowVersion, "R-1", "North", Issued, From, To, new DateOnly(2026, 2, 15), Flags), default);

        await using var activate = await h.NextRequestAsync();
        await activate.ActivatePermit.HandleAsync(permit.Id, default);

        // The permit ended on 15 February: the row of 20 March is outside it, and that is approved.
        var flag = (await h.Get.HandleAsync(TypeCode, default)).HeaderFields.Single(f => f.SystemRole == "report.form300").Code;
        var subject = await StreamAsync(flag);
        Assert.Equal("Unknown permit", await ReportedPermitAsync(subject));

        await using var open = await h.NextRequestAsync();
        var opened = await open.OpenVersion.HandleAsync(TypeCode, default);
        PermitTypeColumnDto[] extended = [.. opened.HeaderFields, HeaderField("Extended", "Date")];
        await using var put = await h.NextRequestAsync();
        var draft = await put.Replace.HandleAsync(TypeCode, Request(opened, WithRole(extended, "permit.actualEnd", "Extended")), default);

        await using var publish = await h.NextRequestAsync();
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => publish.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("the end date moves", draft.RowVersion), default));
        Assert.Equal("err.ECR-PRM-0422.headerRoleApprovedMonths", refused.Details!["messageKey"]);
        Assert.Equal(("permit.actualEnd", "1", $"S{TypeCode} 2026-03"), (refused.Details["role"], refused.Details["count"], refused.Details["months"]));
        Assert.Equal("Unknown permit", await ReportedPermitAsync(subject));
        Assert.DoesNotContain(await StoredHeaderAsync(), f => f.StartsWith("Extended=", StringComparison.Ordinal));

        await using (var db = sql.CreateContext())
        {
            await db.CalcSubjectPeriods.Where(p => p.CalcSubjectId == subject)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, CalcSubjectPeriodStatus.Open));
        }

        await using var again = await h.NextRequestAsync();
        var current = await again.Get.HandleAsync(TypeCode, default);
        await again.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("the end date moves", current.RowVersion), default);
        Assert.Contains("Extended=permit.actualEnd", await StoredHeaderAsync());
        Assert.Equal("R-1", await ReportedPermitAsync(subject));
    }

    /// <summary>
    /// The end date of a permit that starts in May changes, March is approved: no report of March can change, so the type is published.
    /// Mutation: leave out <c>Touches</c> in <c>PermitReportMonths</c> - the move is refused because of a month it has nothing to do with.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Approved_month_before_the_changed_permit_is_valid_does_not_stop_the_move()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PermitFixtures.PublishTypeAsync(h, TypeCode);
        var may = new DateOnly(2026, 5, 1);
        await using var create = await h.NextRequestAsync();
        var permit = await create.CreatePermit.HandleAsync(new CreatePermitRequest(TypeCode, "R-1", null, Issued, may, To, Flags), default);
        await using var update = await h.NextRequestAsync();
        await update.UpdatePermit.HandleAsync(
            permit.Id, new UpdatePermitRequest(permit.RowVersion, "R-1", null, Issued, may, To, new DateOnly(2026, 8, 15), Flags), default);
        await using var activate = await h.NextRequestAsync();
        await activate.ActivatePermit.HandleAsync(permit.Id, default);
        await StreamAsync((await h.Get.HandleAsync(TypeCode, default)).HeaderFields.Single(f => f.SystemRole == "report.form300").Code);

        await using var open = await h.NextRequestAsync();
        var opened = await open.OpenVersion.HandleAsync(TypeCode, default);
        await using var put = await h.NextRequestAsync();
        var draft = await put.Replace.HandleAsync(
            TypeCode, Request(opened, WithRole([.. opened.HeaderFields, HeaderField("Extended", "Date")], "permit.actualEnd", "Extended")), default);
        await using var publish = await h.NextRequestAsync();
        await publish.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("March isn't concerned", draft.RowVersion), default);

        Assert.Contains("Extended=permit.actualEnd", await StoredHeaderAsync());
    }

    /// <summary>A move that gives no permit another value changes no report: approved months don't stop it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Move_between_fields_with_the_same_values_is_published_beside_approved_months()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PermitFixtures.PublishTypeAsync(h, TypeCode);
        await using var create = await h.NextRequestAsync();
        var permit = await create.CreatePermit.HandleAsync(new CreatePermitRequest(TypeCode, "R-1", null, null, From, To, Flags), default);
        await using var activate = await h.NextRequestAsync();
        await activate.ActivatePermit.HandleAsync(permit.Id, default);
        await StreamAsync((await h.Get.HandleAsync(TypeCode, default)).HeaderFields.Single(f => f.SystemRole == "report.form300").Code);

        await using var open = await h.NextRequestAsync();
        var opened = await open.OpenVersion.HandleAsync(TypeCode, default);
        await using var put = await h.NextRequestAsync();
        var draft = await put.Replace.HandleAsync(
            TypeCode, Request(opened, WithRole([.. opened.HeaderFields, HeaderField("Extended", "Date")], "permit.actualEnd", "Extended")), default);
        await using var publish = await h.NextRequestAsync();
        await publish.Publish.HandleAsync(TypeCode, new PublishPermitTypeRequest("no permit has an end date", draft.RowVersion), default);

        Assert.Contains("Extended=permit.actualEnd", await StoredHeaderAsync());
    }

    /// <summary>A stream whose rows belong to permits of the type with the flag: one row on 20 March 2026, its month approved.</summary>
    private async Task<int> StreamAsync(string flagField)
    {
        await using var db = sql.CreateContext();
        var source = new DataSource(
            EcrCode.Create("S_" + TypeCode), PermitHarness.Text("source"), ExternalTransport.Sql, "sql://test", "secret-" + TypeCode);
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, "V_" + TypeCode, RegistrySourceKind.External, SourceEntityKind.TemplateView);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        var subject = new CalcSubject(
            "S" + TypeCode, "Rows", source.Id, string.Empty, "EventId", "Start", null, CalcSubjectGrain.Event, null,
            new CalcSubjectStreamSettings(entity.Id, "EventId", null, null, null, null, TypeCode, CalcSubjectUnpackKind.None, null, null, false, null));
        db.CalcSubjects.Add(subject);
        await db.SaveChangesAsync();

        var day = new DateTime(2026, 3, 20, 0, 0, 0, DateTimeKind.Utc);
        var row = new CalcSubjectSourceRow(subject.Id, "r1");
        row.Set("r1", day, 202603, day, null, "{}", CalcSubjectValues.Hash("{}"), day);
        db.CalcSubjectSourceRows.Add(row);
        db.CalcSubjectPermitRules.Add(new CalcSubjectPermitRule(subject.Id, 1, CalcSubjectRuleOp.Any, null, flagField));
        db.CalcSubjectPeriods.Add(new CalcSubjectPeriod(subject.Id, 202603));
        await db.SaveChangesAsync();
        await db.CalcSubjectPeriods.Where(p => p.CalcSubjectId == subject.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, CalcSubjectPeriodStatus.Approved));
        return subject.Id;
    }

    private async Task<string> ReportedPermitAsync(int subjectId)
    {
        await using var db = sql.CreateContext();
        return await db.Database.SqlQuery<string>(
            $"SELECT PermitLabel AS Value FROM rpt.v_CalcSubjectRow WHERE CalcSubjectId = {subjectId}").SingleAsync();
    }
}
