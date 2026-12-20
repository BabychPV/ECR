import type { NotificationRule } from '@/features/notifications/api';

/**
 * Draft of the notification rule matrix (`RulesMatrixPanel`) and its comparison with
 * the baseline (audit U14a).
 *
 * ⚠ A separate module, not functions inside the panel: "what counts as a change" is a
 * decision that the panel, the test and the `UnsavedGuard` registration must read
 * identically, and it is simpler to verify without rendering.
 */

/** The event being notified about. */
export type EventKind = NotificationRule['eventKind'];

/** The severity threshold of a rule. */
export type Severity = NotificationRule['minSeverity'];

/** A draft cell: whether the rule is active and with which threshold. */
export interface Cell {
  readonly isEnabled: boolean;
  readonly minSeverity: Severity;
}

export type Draft = ReadonlyMap<string, Cell>;

/** The address of a cell in the draft. */
export function cellKey(eventKind: EventKind, channelId: number): string {
  return `${eventKind}:${String(channelId)}`;
}

/** A draft from the server response. */
export function draftOf(rules: readonly NotificationRule[]): Draft {
  return new Map(
    rules.map((rule) => [
      cellKey(rule.eventKind, rule.channelId),
      { isEnabled: rule.isEnabled, minSeverity: rule.minSeverity },
    ]),
  );
}

/**
 * What a cell REALLY means to the server: the threshold, if the rule is active, otherwise
 * "disabled".
 *
 * ⛔ The threshold of a disabled cell does not get into the `PUT` body (see
 * `RulesMatrixPanel.enabledRules`), so it is not a change either: unticking the checkbox,
 * changing the threshold to nowhere and ticking the checkbox back is a return to the
 * original state, not an edit that needs a prompt on leaving.
 */
function meaning(cell: Cell | undefined): string {
  return cell?.isEnabled === true ? cell.minSeverity : 'off';
}

/** How many draft cells mean something different from the baseline. */
export function changedCells(seed: Draft, draft: Draft): number {
  const keys = new Set([...seed.keys(), ...draft.keys()]);
  let changed = 0;

  for (const key of keys) {
    if (meaning(seed.get(key)) !== meaning(draft.get(key))) changed++;
  }

  return changed;
}
