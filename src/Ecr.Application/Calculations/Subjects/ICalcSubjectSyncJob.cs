// src/Ecr.Application/Calculations/Subjects/ICalcSubjectSyncJob.cs
using Ecr.Application.Ports;

namespace Ecr.Application.Calculations.Subjects;

/// <summary>
/// ✎ integ-calc-pi-1: маркер задачі синку потоку. ⚠ Простір імен короткий навмисно: повне ім'я типу — код задачі
/// (<c>itg.JobProgress.JobCode</c>, nvarchar(64)).
/// </summary>
public interface ICalcSubjectSyncJob : IBackgroundJob;

/// <summary>Завдання задачі синку.</summary>
/// <param name="SubjectId">Потік.</param>
/// <param name="UserId">Хто запустив; <c>null</c> — розклад.</param>
public sealed record CalcSubjectSyncRequest(int SubjectId, int? UserId = null);
