import type { RegistryEntryHistoryItem } from '@/features/registries/rows/api';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import type { RegistryField } from './rowModel';

/** The entry history cache key: under `['registries']`, so an edit in the drawer refreshes it. */
export const entryHistoryKey = (code: string, entryId: number) =>
  ['registries', 'entryHistory', code, entryId] as const;

/**
 * What changed — in words (RT-15, `kind`).
 *
 * ⚠ For `value` — the field name from the registry description, not the code: a person sees names in the grid. A field that
 * is no longer in the description (removed after the edit) is shown by code — the history about it stays true.
 */
export function historyChangeLabel(item: RegistryEntryHistoryItem, fields: readonly RegistryField[]): string {
  switch (item.kind) {
    case 'value': {
      const field = fields.find((f) => f.code === item.field);
      return (field === undefined ? '' : localized(field.nameL10n)) || item.field || '';
    }
    // ⚠ Keys as literals: the guard `EndpointCoverageTests` must see every string that reaches `t()`.
    case 'created':
      return t('registries.entryHistory.kind.created');
    case 'name':
      return t('registries.entryHistory.kind.name');
    case 'validity':
      return t('registries.entryHistory.kind.validity');
    case 'active':
      return t('registries.entryHistory.kind.active');
    case 'deleted':
      return t('registries.entryHistory.kind.deleted');
    default:
      // A new change kind the client does not know yet: the code, not `⟦…⟧`.
      return item.kind;
  }
}

/**
 * The "was" or "became" value for display.
 *
 * ⛔ `display` takes precedence: for `Lookup` `value` is the target Id, and a person needs the name; for `Unit` —
 * the unit code. Numbers — as a string as is: `Number(...)` would cut digits.
 *
 * ⚠ `validity` — an ISO 8601 interval `2026-01-01/2027-01-01`, an open end — `..`.
 */
export function historyValueText(item: RegistryEntryHistoryItem, side: 'old' | 'new'): string {
  const value = side === 'old' ? item.oldValue : item.newValue;
  const display = side === 'old' ? item.oldDisplay : item.newDisplay;

  if (value === null) return display ?? '';

  if (item.kind === 'validity') {
    const [from = '..', to = '..'] = value.split('/');
    const open = t('registries.entryHistory.openEnded');
    return `${from === '..' ? open : from} — ${to === '..' ? open : to}`;
  }

  if (item.kind === 'active') {
    if (value === 'true') return t('registries.entryHistory.yes');
    if (value === 'false') return t('registries.entryHistory.no');
  }

  return display ?? value;
}
