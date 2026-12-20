// src/Ecr.Application/Ports/ITemplateBatchRecalculationJob.cs
namespace Ecr.Application.Ports;

/// <summary>
/// Template batch recalculation (integ-recalc-template-batch, DESIGN §2): ONE queue job recalculates up to 200 documents of
/// one template and year on a mass path (nightly schedule first). Each document still runs the per-document
/// <see cref="IRecalculationJob"/>; a user's single-document press never comes here (decision Q3).
/// </summary>
public interface ITemplateBatchRecalculationJob : IBackgroundJob;
