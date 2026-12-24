import { clampFrozenCount } from './frozenColumns';

/** What the "freeze columns" dropdown offers (`FrozenColumnsSelect`); apart from `frozenColumns.ts`, which every table needs to be drawn. */

/** How many leading columns the "Freeze columns" dropdown offers. */
export const MaxFrozenChoices = 8;

/** Dropdown value for "Default". */
export const FrozenDefaultChoice = 'default';

/** Dropdown value for "None". */
export const FrozenNoneChoice = '0';

/** Dropdown item. */
export interface FrozenChoice {
  /** `default`, `0` (None) or the number of columns (string) including the label column. */
  readonly value: string;
  /** For "Up to column X" items: the column header; `null` - for service items. */
  readonly columnName: string | null;
}

/**
 * Choice items: None, "up to column X" for the first `MaxFrozenChoices` columns, Default.
 * The last column is not offered (at least one stays scrollable).
 */
export function frozenChoices(columnNames: readonly string[]): FrozenChoice[] {
  const upTo = Math.min(MaxFrozenChoices, Math.max(0, columnNames.length - 1));
  const choices: FrozenChoice[] = [{ value: FrozenDefaultChoice, columnName: null }, { value: FrozenNoneChoice, columnName: null }];

  for (let index = 1; index <= upTo; index += 1) {
    choices.push({ value: String(index), columnName: columnNames[index - 1] ?? '' });
  }

  return choices;
}

/** Dropdown value for the user's current choice. */
export function frozenChoiceValue(override: number | undefined, totalColumns: number): string {
  if (override === undefined) return FrozenDefaultChoice;

  return String(clampFrozenCount(override, totalColumns));
}

/** Dropdown value -> user's choice; `undefined` - "Default". */
export function frozenOverrideOfChoice(value: string | null): number | undefined {
  if (value === null || value === FrozenDefaultChoice) return undefined;

  const parsed = Number.parseInt(value, 10);

  return Number.isInteger(parsed) && parsed >= 0 ? parsed : undefined;
}
