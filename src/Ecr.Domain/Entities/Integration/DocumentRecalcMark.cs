// src/Ecr.Domain/Entities/Integration/DocumentRecalcMark.cs
namespace Ecr.Domain.Entities.Integration;

/// <summary>
/// ✎ integ-recalc-coalesce (рішення людини 17.12): довговічна позначка «документ × період треба перерахувати» —
/// <c>itg.DocumentRecalcMark</c>.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Черга Quartz — у пам'яті процесу. Перерахунок, що чекав лок документа (<c>RecalculationDocumentLock</c>), і сам
/// прогін, що йшов, зникали разом із процесом: правка лишалась закомічена, а обчислене — застаріле без жодного сліду.
/// Рядок пишуть (1) прогін, що взяв лок, — на свої періоди, і (2) задача, що лок не взяла, — «змінено під час прогону»;
/// кожен запис піднімає <see cref="Revision"/>. Прогін, завершуючись (успіх, провал, відкладення), знімає лише рядки зі
/// СВОЄЮ ревізією: позначка, піднята під час прогону, переживає його — її знімає наступний прогін. Що лишилось за
/// вільного лока (процес зник) — ставить знову <c>DocumentRecalcMarkSweeper</c>.
/// </para>
/// <para>Пише й читає лише <c>DocumentRecalcMarks</c> сирим SQL, тому доменних методів немає.</para>
/// </remarks>
public sealed class DocumentRecalcMark
{
    private DocumentRecalcMark() { }

    /// <summary>Документ.</summary>
    public long DocumentId { get; private set; }

    /// <summary>Період (<c>yyyyMM</c>).</summary>
    public int PeriodKey { get; private set; }

    /// <summary>Номер запису позначки: прогін знімає лише ту, яку сам поставив.</summary>
    public long Revision { get; private set; }

    /// <summary>Останній запис позначки, UTC (годинник СУБД).</summary>
    public DateTime MarkedAt { get; private set; }
}
