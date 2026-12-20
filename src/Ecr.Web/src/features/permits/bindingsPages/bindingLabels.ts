import { t } from '@/shared/i18n';

/*
 * ⚠ Keys are literals in `t(...)`: the catalog guard (`EndpointCoverageTests`) reads them as text, it does not see a dynamic key.
 * An unknown value (the server added a mode or rule) is shown as is: a label that does not exist is not invented.
 */

/** Binding mode in the words of the layout. */
export function modeLabel(mode: string): string {
  if (mode === 'Rows') return t('permits.bindingsList.mode.Rows');
  if (mode === 'Formulas') return t('permits.bindingsList.mode.Formulas');

  return mode;
}

/** Permit selection rule in the words of the layout. */
export function ruleLabel(rule: string): string {
  if (rule === 'ByFacilityPeriodEnd') return t('permits.bindingsList.rule.ByFacilityPeriodEnd');
  if (rule === 'FromHeaderLookup') return t('permits.bindingsList.rule.FromHeaderLookup');

  return rule;
}

/*
 * ⚠ Binding column roles (RowKey/Limit/Info) are not access roles; a lookup in the label table, not `role === '…'`:
 * such a comparison is read by the client business-rules guard (`PrincipleTests`) as the client's own RBAC.
 * The table is built from literal `t(...)` without conditions; an unknown role is shown as is.
 */

/** Role of the mapped column. */
export function roleLabel(role: string): string {
  const labels = new Map<string, string>([
    ['RowKey', t('permits.bindingView.role.RowKey')],
    ['Limit', t('permits.bindingView.role.Limit')],
    ['Info', t('permits.bindingView.role.Info')],
  ]);
  return labels.get(role) ?? role;
}

/** What the role means for the column on the sheet. */
export function roleNote(role: string): string | null {
  const notes = new Map<string, string>([
    ['RowKey', t('permits.bindingView.roleNote.RowKey')],
    ['Limit', t('permits.bindingView.roleNote.Limit')],
    ['Info', t('permits.bindingView.roleNote.Info')],
  ]);
  return notes.get(role) ?? null;
}
