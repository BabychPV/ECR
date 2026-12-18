import type { PatchCellsResponse } from '@/api/types';

/**
 * Зауваження `Warning`/`Info`, які сервер повертає в УСПІШНІЙ відповіді
 * `PATCH` комірок (`PatchCellsResponse.validation`, R-B3).
 *
 * ⛔ До цього сітка брала з `validation` лише `ECR-CALC-0437` (обов'язкові
 * вхідні колонки), а решту відкидала мовчки: правило рівня `Warning` чи
 * `Info` спрацьовувало, запис проходив — і оператор про зауваження не
 * дізнавався до перевірки документа.
 *
 * ⚠ Як і `requiredInputWarnings`, зауваження живуть по РЯДКАХ: новий патч
 * замінює зауваження своїх рядків і рівня таблиці (`rowKey = null`), а чужих
 * рядків не чіпає.
 */
export interface PatchNotice {
  readonly rowKey: string | null;
  readonly columnCode: string | null;
  readonly ruleCode: string;
  readonly severity: 'Warning' | 'Info';
  readonly message: string;
}

/** Коди, які сітка показує власним блоком (`requiredInputWarnings`). */
const OwnBlockRuleCodes = new Set(['ECR-CALC-0437']);

export function mergePatchNotices(
  previous: readonly PatchNotice[],
  touchedRowKeys: ReadonlySet<string>,
  validation: PatchCellsResponse['validation'],
): readonly PatchNotice[] {
  const kept = previous.filter((notice) => notice.rowKey !== null && !touchedRowKeys.has(notice.rowKey));
  const fresh = validation
    .filter((m) => !OwnBlockRuleCodes.has(m.ruleCode) && (m.severity === 'Warning' || m.severity === 'Info'))
    .map(
      (m): PatchNotice => ({
        rowKey: m.rowKey,
        columnCode: m.columnCode,
        ruleCode: m.ruleCode,
        severity: m.severity === 'Warning' ? 'Warning' : 'Info',
        message: m.message,
      }),
    );

  return [...kept, ...fresh];
}
