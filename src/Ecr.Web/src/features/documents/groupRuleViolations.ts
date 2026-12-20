import type { TemplateStructureDto } from '@/api/types';

/**
 * Exactly what the check reads: a sheet — identifier and group. ⚠ Not the whole
 * structure: the document creation dialog takes sheets from
 * `GET /projects/{id}/document-template` (V-12), where there are no tables.
 */
type Composition = {
  sheets: readonly Pick<TemplateStructureDto['sheets'][number], 'id' | 'sheetGroup'>[];
  groupRules: TemplateStructureDto['groupRules'];
};
import { t } from '@/shared/i18n';

/** /** Rule "all sheets of the group are mandatory" — the same code as on the server. */
const RequiresAll = 0;

/** /** Rule "at least one sheet of the group" — the same code as on the server. */
const RequiresOne = 1;

/**
 * Live warning about `SheetGroupRule` violations (the directive "live
 * warning about SheetGroupRule violations", `ФВ-3.2`).
 *
 * ⛔ Before this, composition violations were learned only after clicking "Save" —
 * `CreateDocumentModal.tsx` had no client-side check at all, and the server
 * (`DocumentStore.ValidateCompositionAsync`) was the only one that computed it.
 *
 * ⚠ Deliberately mirrors EXACTLY the same pair of rules that the server really
 * checks today — `RequiresAll` (0) and `RequiresOne` (1).
 * `Excludes` (2) is not checked by the server (`DocumentStore.ValidateCompositionAsync`
 * has no branch for it), and warning about a rule the server does not
 * apply would mean diverging from it rather than backing it up: the client
 * would block a combination that the server would accept without any objection.
 *
 * ⚠ The server deliberately remains the last line of truth (the "Save" button here is not
 * blocked) — just in case this copy ever diverges from
 * the original.
 */
export function groupRuleViolations(
  structure: Composition | undefined,
  selectedSheetIds: readonly number[],
): string[] {
  if (structure === undefined) {
    return [];
  }

  const chosen = new Set(selectedSheetIds);
  const messages: string[] = [];

  for (const rule of structure.groupRules) {
    const inGroup = structure.sheets.filter((sheet) => sheet.sheetGroup === rule.sheetGroup);
    if (inGroup.length === 0) {
      continue;
    }

    const picked = inGroup.filter((sheet) => chosen.has(sheet.id)).length;

    if (rule.ruleKind === RequiresAll && picked > 0 && picked < inGroup.length) {
      messages.push(
        t('documents.groupRuleRequiresAll', { group: rule.sheetGroup, picked, total: inGroup.length }),
      );
    }

    if (rule.ruleKind === RequiresOne && picked === 0) {
      messages.push(t('documents.groupRuleRequiresOne', { group: rule.sheetGroup }));
    }
  }

  return messages;
}
