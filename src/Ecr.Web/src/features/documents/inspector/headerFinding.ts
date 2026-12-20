import type { ValidationFindingDto } from '@/api/types';

/*
 * ⚠ A separate module, not in `inspectorModel.ts` (`D-132`): `DocumentPage` needs
 * only this check, and a static import of the inspector model pulled the whole module
 * into the route chunk, although the inspector itself is a lazy chunk.
 */

/** The document header finding rule (`tableDefId` 0) — leads to the header panel. */
export const HeaderFindingRule = 'ECR-HDR-0422';

/** Document header finding: the address is the header panel, not a cell. */
export function isHeaderFinding(finding: ValidationFindingDto): boolean {
  return finding.tableDefId === 0 && finding.ruleCode === HeaderFindingRule;
}
