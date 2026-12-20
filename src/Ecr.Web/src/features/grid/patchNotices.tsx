import type { PatchCellsResponse } from '@/api/types';

/**
 * `Warning`/`Info` issues that the server returns in a SUCCESSFUL response
 * to a cell `PATCH` (`PatchCellsResponse.validation`, R-B3).
 *
 * ⛔ Until now the grid took from `validation` only `ECR-CALC-0437` (required
 * input columns) and silently dropped the rest: a `Warning`- or
 * `Info`-level rule fired, the write went through - and the operator did not learn about the issue
 * until the document check.
 *
 * ⚠ Like `requiredInputWarnings`, the issues live per ROW: a new patch
 * replaces the issues of its own rows and the table level (`rowKey = null`), and does not touch other
 * rows.
 */
export interface PatchNotice {
  readonly rowKey: string | null;
  readonly columnCode: string | null;
  readonly ruleCode: string;
  readonly severity: 'Warning' | 'Info';
  readonly message: string;
}

/** Codes the grid shows in its own block (`requiredInputWarnings`). */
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
