// src/Ecr.Application/Ports/IRowMonthFillJob.cs
namespace Ecr.Application.Ports;

/// <summary>
/// fx-month-rows-two-numbers: once after the update, gives the rows of year tables that hold their months in rows the month they belong to.
/// Only where the table proves it; it changes no number and recalculates nothing; it queues the report views of the template.
/// </summary>
public interface IRowMonthFillJob : IBackgroundJob
{
    /// <summary>One target: several starts give one job.</summary>
    public const string Target = "row-months";
}
