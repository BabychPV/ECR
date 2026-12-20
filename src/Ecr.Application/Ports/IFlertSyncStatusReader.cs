// src/Ecr.Application/Ports/IFlertSyncStatusReader.cs
namespace Ecr.Application.Ports;

/// <summary>One-off gas composition import job FLERT → ECR (<c>D-476</c>, D-NEW): the marker for queuing "Import from FLERT".</summary>
public interface IFlertCompositionSyncJob : IBackgroundJob;

/// <summary>State of the FLERT import for the "Gas composition" page (<c>D-476</c>, D-NEW): the last run.</summary>
public interface IFlertSyncStatusReader
{
    /// <summary>Reads the state; no runs yet — <see cref="FlertSyncStatusDto.LastRun"/> = <c>null</c>.</summary>
    /// <param name="ct">Cancellation.</param>
    public Task<FlertSyncStatusDto> ReadAsync(CancellationToken ct);
}

/// <summary>State of the FLERT import.</summary>
/// <param name="LastRun">Last run; <c>null</c> — there has been none.</param>
public sealed record FlertSyncStatusDto(FlertSyncRunDto? LastRun);

/// <summary>One FLERT sync run (<c>itg.MaintenanceRun</c> <c>flert-composition-sync</c>).</summary>
/// <param name="StartedAt">Start, UTC.</param>
/// <param name="FinishedAt">End, UTC; <c>null</c> — still running.</param>
/// <param name="Status"><c>Running</c>, <c>Succeeded</c>, <c>Degraded</c> or <c>Failed</c>.</param>
/// <param name="Reason">Why the snapshot was not applied (<c>disabled</c>, <c>emptyResult</c>, <c>deactivationLimit</c>…); <c>null</c> — applied.</param>
/// <param name="SourceRows">Rows read from FLERT.</param>
/// <param name="Added">Records created (all mirror reference lists).</param>
/// <param name="Updated">Records changed.</param>
/// <param name="Deactivated">Records disabled.</param>
/// <param name="Reactivated">Enabled again.</param>
/// <param name="IssueCount">Remarks of the run.</param>
/// <param name="Message">First remark of the "error" level or the failure text; <c>null</c> — none.</param>
public sealed record FlertSyncRunDto(
    DateTime StartedAt,
    DateTime? FinishedAt,
    string Status,
    string? Reason,
    int SourceRows,
    int Added,
    int Updated,
    int Deactivated,
    int Reactivated,
    int IssueCount,
    string? Message);
