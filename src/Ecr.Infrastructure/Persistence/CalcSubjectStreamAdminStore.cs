using System.Text.Json;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence.Deletion;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>✎ integ-calc-pi-1 (AC-6): administration of the stream configuration.</summary>
/// <remarks>
/// A write is one transaction: the subject, then the parts (slots, rules, view columns, project links and filters) are replaced
/// entirely. Rows and the sync state are not touched: another range or rule will change on the next sync (range signature).
/// </remarks>
public sealed class CalcSubjectStreamAdminStore(
    EcrDbContext db, CalcSubjectSyncStore sync, IAuditWriter? audit = null, ICurrentUser? author = null, IClock? clock = null,
    IAccessDecisionService? access = null)
    : ICalcSubjectStreamAdminStore
{
    /// <summary>Datasets named in a refusal; the rest is told as a count.</summary>
    private const int MaxNamedDatasets = 6;

    /// <inheritdoc />
    public async Task<CalcSubjectStreamDto?> LoadAsync(int subjectId, CancellationToken ct)
    {
        var s = await db.CalcSubjects.AsNoTracking().FirstOrDefaultAsync(x => x.Id == subjectId, ct).ConfigureAwait(false);
        if (s?.Stream() is not { } stream)
        {
            return null;
        }

        var slots = await db.CalcSubjectSlots.AsNoTracking().Where(x => x.CalcSubjectId == subjectId).OrderBy(x => x.Ordinal)
            .Select(x => new CalcSubjectSlotDto(x.Name, x.DataType)).ToListAsync(ct).ConfigureAwait(false);
        var rules = await db.CalcSubjectMethodologyRules.AsNoTracking().Where(x => x.CalcSubjectId == subjectId).OrderBy(x => x.Ordinal)
            .ToListAsync(ct).ConfigureAwait(false);
        var permits = await db.CalcSubjectPermitRules.AsNoTracking().Where(x => x.CalcSubjectId == subjectId).OrderBy(x => x.Ordinal)
            .ToListAsync(ct).ConfigureAwait(false);
        var columns = await db.CalcSubjectViewColumns.AsNoTracking().Where(x => x.CalcSubjectId == subjectId).OrderBy(x => x.Ordinal)
            .ToListAsync(ct).ConfigureAwait(false);
        var links = await db.CalcSubjectProjects.AsNoTracking().Where(x => x.CalcSubjectId == subjectId).OrderBy(x => x.ProjectId)
            .ToListAsync(ct).ConfigureAwait(false);
        var filters = await db.CalcSubjectProjectFilters.AsNoTracking().Where(x => x.CalcSubjectId == subjectId)
            .OrderBy(x => x.ProjectId).ThenBy(x => x.Ordinal).ToListAsync(ct).ConfigureAwait(false);

        var shadowOf = s.ShadowOfId is null
            ? null
            : await db.CalcSubjects.AsNoTracking().Where(x => x.Id == s.ShadowOfId).Select(x => x.Code).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return new CalcSubjectStreamDto(
            s.Id, s.Code, s.Name, s.DataSourceId, stream.SourceEntityId, s.KeyColumns(), s.DateColumn, s.MethodologyId, s.Grain.ToString(), s.IsActive,
            stream.EventIdColumn, stream.ModifiedColumn, stream.RangeColumn, stream.ScheduleCron, stream.PermitFormColumn, stream.PermitTypeCode,
            stream.UnpackKind.ToString(), stream.UnpackColumnPattern, stream.UnpackSeparator, stream.UnpackDropWithoutSeparator, stream.UnpackKeySlots,
            slots,
            [.. rules.Select(r => new CalcSubjectRuleDto(r.Column, r.Op.ToString(), r.Value, r.MethodologyId))],
            [.. permits.Select(r => new CalcSubjectPermitRuleDto(r.Op.ToString(), r.Value, r.PermitFlagField))],
            [.. columns.Select(c => new CalcSubjectViewColumnDto(c.Kind.ToString(), c.SourceName, c.ColumnName, c.DataType, c.IsVisible))],
            [.. links.Select(l => new CalcSubjectProjectLinkDto(
                l.ProjectId, l.OffsetBeforeDays, l.OffsetAfterDays,
                [.. filters.Where(f => f.ProjectId == l.ProjectId).Select(f => new CalcSubjectRuleDto(f.Column, f.Op.ToString(), f.Value))]))],
            string.IsNullOrWhiteSpace(s.SourceQuery) ? null : s.SourceQuery,
            ShadowOfCode: shadowOf)
        {
            ShadowOfId = s.ShadowOfId,
        };
    }

    /// <inheritdoc />
    public Task<int> SaveAsync(int? subjectId, CalcSubjectStreamDto config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        var grain = Enum.Parse<CalcSubjectGrain>(config.Grain, true);
        var stream = new CalcSubjectStreamSettings(
            config.SourceEntityId, config.EventIdColumn, config.ModifiedColumn, config.RangeColumn, config.ScheduleCron, config.PermitFormColumn,
            config.PermitTypeCode, Enum.Parse<CalcSubjectUnpackKind>(config.UnpackKind, true), config.UnpackColumnPattern, config.UnpackSeparator,
            config.UnpackDropWithoutSeparator, config.UnpackKeySlots);
        var keys = string.Join(';', config.KeyColumns.Select(k => k.Trim()));

        // ✎ fx-calc-streams-live-ready (AC-1): the stream query is in the subject's SourceQuery (for a stream empty = the view's default query).
        var query = string.IsNullOrWhiteSpace(config.Query) ? string.Empty : config.Query.Trim();

        return db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            // First in the transaction, before any write: the retirement of a field locks the registry and then reads the rules.
            await RefuseRetiredFlagsAsync(config, ct).ConfigureAwait(false);
            var shadow = await ShadowChangeAsync(subjectId, config, ct).ConfigureAwait(false);
            CalcSubject subject;
            if (subjectId is { } id)
            {
                subject = await db.CalcSubjects.FirstAsync(x => x.Id == id, ct).ConfigureAwait(false);
                subject.SetStream(stream);
                subject.Update(config.Name, config.DataSourceId, query, keys, config.DateColumn, config.MethodologyId, grain,
                    subject.SourceProjectId, config.IsActive);
                await DeletePartsAsync(id, ct).ConfigureAwait(false);
            }
            else
            {
                subject = new CalcSubject(config.Code.Trim(), config.Name, config.DataSourceId, query, keys, config.DateColumn,
                    config.MethodologyId, grain, null, stream);
                if (!config.IsActive)
                {
                    subject.Update(config.Name, config.DataSourceId, query, keys, config.DateColumn, config.MethodologyId, grain, null, false);
                }

                db.CalcSubjects.Add(subject);
            }

            if (shadow is not null)
            {
                subject.SetShadowOf(shadow.To?.Id);
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            var sid = subject.Id;
            if (shadow is not null)
            {
                await WriteShadowChangeAsync(subject, shadow, ct).ConfigureAwait(false);
            }

            short n = 0;
            db.CalcSubjectSlots.AddRange(config.Slots.Select(x => new CalcSubjectSlot(sid, n++, x.Name, x.DataType)));
            n = 0;
            db.CalcSubjectMethodologyRules.AddRange(config.RowMethodologies.Select(x => new CalcSubjectMethodologyRule(
                sid, n++, x.Column!, Enum.Parse<CalcSubjectRuleOp>(x.Op, true), x.Value,
                (x.MethodologyId ?? config.MethodologyId) ?? throw new InvalidOperationException("Rule without a methodology in a stream without a methodology."))));
            n = 0;
            db.CalcSubjectPermitRules.AddRange(config.PermitRules.Select(x => new CalcSubjectPermitRule(
                sid, n++, Enum.Parse<CalcSubjectRuleOp>(x.Op, true), x.Value, x.PermitFlagField)));
            n = 0;
            db.CalcSubjectViewColumns.AddRange(config.ViewColumns.Select(x => new CalcSubjectViewColumn(
                sid, n++, Enum.Parse<CalcSubjectViewColumnKind>(x.Kind, true), x.SourceName, x.ColumnName, x.DataType, x.IsVisible)));
            foreach (var link in config.Projects)
            {
                db.CalcSubjectProjects.Add(new CalcSubjectProject(sid, link.ProjectId, link.OffsetBeforeDays, link.OffsetAfterDays));
                short f = 0;
                db.CalcSubjectProjectFilters.AddRange(link.Filter.Select(x => new CalcSubjectProjectFilter(
                    sid, link.ProjectId, f++, x.Column!, Enum.Parse<CalcSubjectRuleOp>(x.Op, true), x.Value)));
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return sid;
        });
    }

    /// <summary>
    /// Refuses a permit rule that reads a retired field. Under the lock of the registry of the permit header, the one a
    /// retirement takes: whichever of the two comes second sees the other.
    /// </summary>
    private async Task RefuseRetiredFlagsAsync(CalcSubjectStreamDto config, CancellationToken ct)
    {
        if (config.PermitRules.Count == 0 || string.IsNullOrWhiteSpace(config.PermitTypeCode))
        {
            return;
        }

        var header = await db.PermitTypeDefs.AsNoTracking()
            .Where(t => t.Code == config.PermitTypeCode)
            .Select(t => (int?)t.HeaderRegistryDefId)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (header is not { } registryId)
        {
            return;
        }

        _ = await db.Database
            .SqlQuery<int>($"SELECT DefinitionVersion AS Value FROM cfg.RegistryDef WITH (UPDLOCK, HOLDLOCK) WHERE Id = {registryId}")
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);
        var flags = config.PermitRules.Select(r => r.PermitFlagField).ToList();
        var retired = await (
                from field in db.RegistryFieldDefs.AsNoTracking()
                where field.RegistryDefId == registryId && field.RetiredAt != null && flags.Contains(field.Code)
                join registry in db.RegistryDefs.AsNoTracking() on field.RegistryDefId equals registry.Id
                select new { Field = field.Code, Registry = registry.Code })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (retired is not null)
        {
            var sees = await RegistrySight.OfAsync(access, author?.UserId, ct).ConfigureAwait(false);
            if (!sees(registryId))
            {
                throw new BusinessRuleException(
                    "ECR-REG-0422",
                    $"A permit rule of stream {config.Code} reads the retired field {retired.Field} of the registry behind the permit type.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-REG-0422.streamReadsRetiredHidden",
                        ["fieldCode"] = retired.Field,
                    });
            }

            throw new BusinessRuleException(
                "ECR-REG-0422",
                $"A permit rule of stream {config.Code} reads the retired field {retired.Field} of registry {retired.Registry}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0422.streamReadsRetired",
                    ["fieldCode"] = retired.Field,
                    ["registryCode"] = retired.Registry,
                });
        }
    }

    /// <summary>
    /// F198: what this save does to the mark "Shadow of"; <c>null</c> - nothing, and then nothing is asked. A mark takes the stream out of the
    /// reports, and clearing it brings the stream back: what would be lost or counted twice by that is refused with a reason. All calculations
    /// concerned are locked first: of two saves that would make a chain together, the second one sees the first.
    /// </summary>
    private async Task<ShadowChange?> ShadowChangeAsync(int? subjectId, CalcSubjectStreamDto config, CancellationToken ct)
    {
        // A page opened before the update does not send the field: the mark stays as it is.
        if (subjectId is not null && !config.ShadowOfIdSpecified)
        {
            return null;
        }

        var wanted = config.ShadowOfId;
        var self = await MarkAsync(subjectId, ct).ConfigureAwait(false);

        // The stored code: a save does not change it, whatever the page sent, and the datasets and the view know the stream by it.
        var code = self?.Code ?? config.Code.Trim();
        if (wanted is not null && wanted == subjectId)
        {
            throw WrongShadow(CalcSubjectStreamService.ShadowOfItselfKey, code, null);
        }

        if (self?.ShadowOfId == wanted)
        {
            return null;
        }

        // FORCESEEK: found by the id, a row is locked in the table itself, where the publication of a dataset locks it. In a small table the server
        // may walk through an index instead and lock the row only there, and then the two do not wait for each other.
        var (first, second, third) = (subjectId ?? 0, wanted ?? 0, self?.ShadowOfId ?? 0);
        _ = await db.Database
            .ExecuteSqlAsync(
                $"DECLARE @held int; SELECT @held = COUNT(*) FROM calc.CalcSubject WITH (UPDLOCK, HOLDLOCK, FORCESEEK) WHERE Id IN ({first}, {second}, {third});",
                ct)
            .ConfigureAwait(false);
        self = await MarkAsync(subjectId, ct).ConfigureAwait(false);
        if (self?.ShadowOfId == wanted)
        {
            return null;
        }

        var from = await MarkAsync(self?.ShadowOfId, ct).ConfigureAwait(false);
        var to = await MarkAsync(wanted, ct).ConfigureAwait(false);
        if (wanted is { } baseId)
        {
            await RefuseWrongBaseAsync(self, code, baseId, to, ct).ConfigureAwait(false);
            if (from is null)
            {
                await RefuseLeavingReportsAsync(self, code, to!, ct).ConfigureAwait(false);
            }
        }
        else if (self is not null && from is not null)
        {
            await RefuseCountedTwiceAsync(self, from, ct).ConfigureAwait(false);
        }

        return new ShadowChange(from, to);
    }

    private async Task<Mark?> MarkAsync(int? subjectId, CancellationToken ct)
        => subjectId is not { } id
            ? null
            : await db.CalcSubjects.AsNoTracking().Where(s => s.Id == id)
                .Select(s => new Mark(s.Id, s.Code, s.ShadowOfId, s.DeletedAt)).FirstOrDefaultAsync(ct).ConfigureAwait(false);

    /// <summary>The chosen calculation exists, is not a shadow itself, and the stream has no shadow of its own.</summary>
    private async Task RefuseWrongBaseAsync(Mark? self, string code, int baseId, Mark? to, CancellationToken ct)
    {
        if (to is null || to.DeletedAt is not null)
        {
            throw WrongShadow(
                CalcSubjectStreamService.ShadowBaseMissingKey, code,
                to?.Code ?? "#" + baseId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (to.ShadowOfId is not null)
        {
            throw WrongShadow(CalcSubjectStreamService.ShadowOfShadowKey, code, to.Code);
        }

        if (self is not null
            && await db.CalcSubjects.AsNoTracking().Where(s => s.ShadowOfId == self.Id).OrderBy(s => s.Code).Select(s => s.Code)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } shadow)
        {
            throw WrongShadow(CalcSubjectStreamService.ShadowHasShadowKey, code, shadow);
        }
    }

    /// <summary>
    /// An ordinary stream becomes a shadow: its view <c>rpt.cs_</c> is dropped, and its months leave the reports. Refused while a published dataset
    /// reads the stream (the view of the whole dataset would break) and while it has approved months. The months of archived years are in the same
    /// table: the archive moves the results, not the state of the month.
    /// </summary>
    private async Task RefuseLeavingReportsAsync(Mark? self, string code, Mark to, CancellationToken ct)
    {
        var readers = (
            from source in db.ReportDatasetSources.AsNoTracking()
            where source.CalcSubjectCode == code
            join revision in db.ReportDatasetRevisions.AsNoTracking() on source.RevisionId equals revision.Id
            where revision.Status == ReportDatasetRevisionStatus.Published
            join dataset in db.ReportDatasets.AsNoTracking() on revision.DatasetId equals dataset.Id
            where dataset.IsActive
            select dataset.Code).Distinct();
        var datasets = await readers.OrderBy(c => c).Take(MaxNamedDatasets + 1).ToListAsync(ct).ConfigureAwait(false);
        if (datasets.Count > MaxNamedDatasets)
        {
            var total = await readers.CountAsync(ct).ConfigureAwait(false);
            throw WrongShadow(
                CalcSubjectStreamService.ShadowInDatasetKey, code, to.Code,
                ("datasets", FormattableString.Invariant($"{string.Join(", ", datasets.GetRange(0, MaxNamedDatasets))}, … ({total})")));
        }

        if (datasets.Count > 0)
        {
            throw WrongShadow(CalcSubjectStreamService.ShadowInDatasetKey, code, to.Code, ("datasets", string.Join(", ", datasets)));
        }

        var approved = self is null ? [] : await ApprovedMonthsAsync(self.Id, ct).ConfigureAwait(false);
        if (approved.Count > 0)
        {
            throw WrongShadow(
                CalcSubjectStreamService.ShadowHasApprovedKey, code, to.Code, ("months", SourceDeleteImpactProviders.Months(approved)));
        }
    }

    /// <summary>A shadow becomes an ordinary stream: a month approved in both would be in the reports twice.</summary>
    private async Task RefuseCountedTwiceAsync(Mark self, Mark from, CancellationToken ct)
    {
        var own = await ApprovedMonthsAsync(self.Id, ct).ConfigureAwait(false);
        if (own.Count == 0)
        {
            return;
        }

        var both = (await ApprovedMonthsAsync(from.Id, ct).ConfigureAwait(false)).Intersect(own).ToList();
        if (both.Count > 0)
        {
            throw WrongShadow(
                CalcSubjectStreamService.ShadowSameApprovedKey, self.Code, from.Code, ("months", SourceDeleteImpactProviders.Months(both)));
        }
    }

    /// <summary>
    /// The approved months, held until the end of the save: an approval waits for it and then asks the mark again
    /// (<see cref="CalcSubjectStore.ApproveAsync"/>).
    /// </summary>
    private Task<List<int>> ApprovedMonthsAsync(int subjectId, CancellationToken ct)
    {
        var approved = (byte)CalcSubjectPeriodStatus.Approved;
        return db.Database
            .SqlQuery<int>($"""
                SELECT PeriodKey AS Value FROM calc.CalcSubjectPeriod WITH (UPDLOCK, HOLDLOCK)
                 WHERE CalcSubjectId = {subjectId} AND Status = {approved}
                """)
            .ToListAsync(ct);
    }

    /// <summary>Who changed the mark, from what and to what - in the transaction of the change.</summary>
    private Task WriteShadowChangeAsync(CalcSubject subject, ShadowChange change, CancellationToken ct)
    {
        if (audit is null || clock is null || author?.UserId is not { } userId)
        {
            throw new InvalidOperationException("The mark \"Shadow of\" is changed only by a signed-in person and with a record in the audit.");
        }

        string Json(Mark? mark)
            => JsonSerializer.Serialize(new { calcSubjectCode = subject.Code, shadowOfId = mark?.Id, shadowOfCode = mark?.Code });

        return audit.WriteStructureChangeAsync(
            new StructureChangeRecord(
                clock.UtcNow,
                TemplateVersionId: 0, // a stream belongs to no template version
                CalcSubjectStreamService.ShadowAuditEntityType,
                subject.Id,
                ChangeClass.Guarded,
                CalcSubjectStreamService.ShadowAuditOperation,
                Json(change.From),
                Json(change.To),
                ChangeReason: null,
                userId,
                author.CorrelationId),
            ct);
    }

    private static BusinessRuleException WrongShadow(
        string messageKey, string code, string? other, (string Name, string Value)? list = null)
    {
        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = messageKey,
            ["field"] = "shadowOfId",
            ["code"] = code,
            ["other"] = other,
        };
        if (list is { } named)
        {
            details[named.Name] = named.Value;
        }

        return new BusinessRuleException(
            "ECR-CALC-0422", $"The mark \"Shadow of\" of stream {code} cannot be changed ({messageKey}, {other}, {list?.Value}).", details);
    }

    /// <summary>A calculation and its mark.</summary>
    private sealed record Mark(int Id, string Code, int? ShadowOfId, DateTime? DeletedAt);

    /// <summary>The calculation of the mark before and after a save.</summary>
    private sealed record ShadowChange(Mark? From, Mark? To);

    private async Task DeletePartsAsync(int id, CancellationToken ct)
    {
        await db.CalcSubjectProjectFilters.Where(x => x.CalcSubjectId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.CalcSubjectProjects.Where(x => x.CalcSubjectId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.CalcSubjectSlots.Where(x => x.CalcSubjectId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.CalcSubjectMethodologyRules.Where(x => x.CalcSubjectId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.CalcSubjectPermitRules.Where(x => x.CalcSubjectId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.CalcSubjectViewColumns.Where(x => x.CalcSubjectId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> CodeTakenAsync(string code, int? exceptId, CancellationToken ct)
        => db.CalcSubjects.AsNoTracking().AnyAsync(x => x.Code == code && (exceptId == null || x.Id != exceptId), ct);

    /// <inheritdoc />
    public async Task<(ExternalTransport Transport, string ViewName)?> FindViewAsync(int dataSourceId, int sourceEntityId, CancellationToken ct)
    {
        var row = await (
                from e in db.SourceEntities.AsNoTracking()
                where e.Id == sourceEntityId && e.DataSourceId == dataSourceId && e.DeletedAt == null
                join d in db.DataSources.AsNoTracking() on e.DataSourceId equals d.Id
                where d.DeletedAt == null // ✎ L-review #1300: a stream is not created and not re-bound to an object in the trash
                select new { d.Transport, e.Code })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return row is null ? null : (row.Transport, row.Code);
    }

    /// <inheritdoc />
    public async Task<ExternalTransport?> FindTransportAsync(int dataSourceId, CancellationToken ct)
        => await db.DataSources.AsNoTracking().Where(d => d.Id == dataSourceId).Select(d => (ExternalTransport?)d.Transport)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> MissingMethodologiesAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var found = await db.Methodologies.AsNoTracking().Where(m => ids.Contains(m.Id)).Select(m => m.Id).ToListAsync(ct).ConfigureAwait(false);
        return [.. ids.Except(found)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> MissingProjectsAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var found = await db.Projects.AsNoTracking().Where(p => ids.Contains(p.Id)).Select(p => p.Id).ToListAsync(ct).ConfigureAwait(false);
        return [.. ids.Except(found)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StreamBindingProject>> BindingProjectsAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var rows = await db.Projects.AsNoTracking().Where(p => ids.Contains(p.Id)).OrderBy(p => p.Id)
            .Select(p => new { p.Id, p.Code, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, p.StreamEnforcement })
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Select(p => new StreamBindingProject(
            p.Id, p.Code, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, p.StreamEnforcement == StreamEnforcement.Enforced))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StreamEnforcementBinding>> EnforcementBindingsAsync(int projectId, CancellationToken ct)
    {
        // The same as the Bound CTE of the pre-check report: streams (SourceEntityId), except reference ones - without a stream methodology
        // and without any methodology rule of the row.
        var rows = await (
                from mine in db.CalcSubjectProjects.AsNoTracking()
                where mine.ProjectId == projectId
                join s in db.CalcSubjects.AsNoTracking() on mine.CalcSubjectId equals s.Id
                where s.SourceEntityId != null
                      && (s.MethodologyId != null || db.CalcSubjectMethodologyRules.Any(r => r.CalcSubjectId == s.Id))
                join l in db.CalcSubjectProjects.AsNoTracking() on s.Id equals l.CalcSubjectId
                join p in db.Projects.AsNoTracking() on l.ProjectId equals p.Id
                orderby s.Code, p.Id
                select new { SubjectId = s.Id, s.Code, p.Id, ProjectCode = p.Code, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, p.StreamEnforcement })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. rows.Select(r => new StreamEnforcementBinding(
            r.SubjectId,
            r.Code,
            new StreamBindingProject(
                r.Id, r.ProjectCode, r.PeriodStart, r.PeriodEnd, r.TimeZoneId, r.StreamEnforcement == StreamEnforcement.Enforced)))];
    }

    /// <inheritdoc />
    public async Task<StreamOwnerlessMonths> OwnerlessMonthsAsync(int projectId, CancellationToken ct)
    {
        // Set 4 of the pre-check report, narrowed to the streams of this project: the owner by the same rule (StreamOwner)
        // as calc.fn_StreamOwner.
        var months = await (
                from mine in db.CalcSubjectProjects.AsNoTracking()
                where mine.ProjectId == projectId
                join r in db.CalcSubjectSourceRows.AsNoTracking() on mine.CalcSubjectId equals r.CalcSubjectId
                group r by new { r.CalcSubjectId, r.PeriodKey } into g
                select new { g.Key.CalcSubjectId, g.Key.PeriodKey, Rows = g.Count() })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (months.Count == 0)
        {
            return new StreamOwnerlessMonths(0, 0);
        }

        var links = await (
                from mine in db.CalcSubjectProjects.AsNoTracking()
                where mine.ProjectId == projectId
                join l in db.CalcSubjectProjects.AsNoTracking() on mine.CalcSubjectId equals l.CalcSubjectId
                join p in db.Projects.AsNoTracking() on l.ProjectId equals p.Id
                select new { l.CalcSubjectId, p.Id, p.Code, p.PeriodStart, p.PeriodEnd, p.TimeZoneId })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var bySubject = links.ToLookup(
            l => l.CalcSubjectId,
            l => new CalcSubjectProjectLink(l.Id, l.Code, l.PeriodStart, l.PeriodEnd, l.TimeZoneId, 0, 0, 0, []));

        var ownerless = months
            .Where(m => StreamOwner.OwnerOf(m.PeriodKey, [.. bySubject[m.CalcSubjectId]]) is null)
            .ToList();
        return new StreamOwnerlessMonths(ownerless.Count, ownerless.Sum(m => m.Rows));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<CalcSubjectProjectLink>> ProjectsAsync(int subjectId, CancellationToken ct) => sync.ProjectsAsync(subjectId, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredCalcSubjectRow>> ReadAllRowsAsync(int subjectId, CancellationToken ct)
        => await db.CalcSubjectSourceRows.AsNoTracking()
            .Where(r => r.CalcSubjectId == subjectId)
            .Select(r => new StoredCalcSubjectRow(r.RowKey, r.SourceTime, r.RowDate, r.ValuesJson) { PeriodKey = r.PeriodKey })
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<CalcSubjectPeriodCounts> PeriodCountsAsync(int subjectId, CancellationToken ct)
    {
        var rowPeriods = await db.CalcSubjectSourceRows.AsNoTracking().Where(r => r.CalcSubjectId == subjectId)
            .Select(r => r.PeriodKey).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var periods = await db.CalcSubjectPeriods.AsNoTracking().Where(p => p.CalcSubjectId == subjectId)
            .Select(p => new { p.PeriodKey, p.Status, p.LastRunId, p.ResultRows }).ToListAsync(ct).ConfigureAwait(false);
        var approved = periods.Where(p => p.Status == CalcSubjectPeriodStatus.Approved).Select(p => p.PeriodKey).ToHashSet();
        var currentRuns = periods.Where(p => p.LastRunId != null).Select(p => p.LastRunId!.Value).ToList();
        var rejected = await db.CalculationIssues.AsNoTracking()
            .CountAsync(i => i.CalcSubjectId == subjectId && currentRuns.Contains(i.CalculationRunId)
                             && i.Kind == CalculationIssue.CategoryRuleRejectedKind, ct)
            .ConfigureAwait(false);
        return new CalcSubjectPeriodCounts(
            rowPeriods.Count(p => !approved.Contains(p)),
            periods.Count(p => p.LastRunId != null),
            approved.Count,
            periods.Sum(p => p.ResultRows),
            rejected);
    }
}
