import type { JSX } from 'react';
import { Badge } from '@mantine/core';
import { t } from '@/shared/i18n';

/**
 * Collection run state badge — LOCAL, not `shared/ui/StatusBadge`
 * (FR-5.23, an explicit requirement of the statement: `Running` — info, `Succeeded` — success,
 * `Degraded` — warning, `Failed` — danger).
 *
 * ⛔ Not the same dictionary as `statusTable.collectionRun`
 * (`shared/ui/StatusBadge.tsx`). That dictionary is a FOUNDATION (a shared resource:
 * `statusTable` is already consumed by `SourcesPage.tsx` and the guard
 * `EndpointCoverageTests.DynamicKeySites` statically lists EVERY one of its
 * keys), and touching it outside this task's allowed file list is not allowed.
 * Besides, it deliberately has no "success" tone: `KIT.md` §1.3 forbids green
 * for "all is well" on a static state. The FR-5.23 statement wants exactly a
 * four-colour scale — this is a deliberate decision of THIS screen, not applied retroactively
 * to the rest of the app.
 *
 * ⚠ Colour tokens — the same `statusSuccess`/`statusWarning`/`statusError`
 * of the theme (`shared/theme/theme.ts`) that already carry a contrast check
 * (`ConsistencyIssuesPage.tsx`, `SourcesPage.tsx`). For `Running` there is no contrasting
 * "information" token in the theme (only three status colours), so the
 * built-in Mantine `blue` is used — the linter forbids bare `red`/
 * `orange` (W4.2), but not `blue`. The gap is named: a `statusInfo` token is worth
 * creating as a separate decision when a second consumer of the "information" tone appears.
 *
 * ⛔ An unknown state (client and server mismatch) is also visible, not silent:
 * `data-state-known="false"` and the label is the code itself, not a silent neutral
 * colour (the same argument as `UnknownStateTone` in `StatusBadge.tsx`).
 */
const Colors: Readonly<Record<string, string>> = {
  Running: 'blue',
  Succeeded: 'statusSuccess',
  Degraded: 'statusWarning',
  Failed: 'statusError',
};

/**
 * The state label — with LITERAL `t(...)` calls, not a key from a variable.
 *
 * ⛔ `t(Tones[state].labelKey)` would be seen by the `EndpointCoverageTests` guard as a
 * DYNAMIC call (the first argument is not a literal) and would require an entry in
 * `DynamicKeySites` — a file outside this task's allowed list. A `switch` with
 * a literal in each branch stays an ordinary `t('...')` for the guard.
 */
export function runStateLabel(state: string): string {
  switch (state) {
    case 'Running':
      return t('collectionRuns.stateRunning');
    case 'Succeeded':
      return t('collectionRuns.stateSucceeded');
    case 'Degraded':
      return t('collectionRuns.stateDegraded');
    case 'Failed':
      return t('collectionRuns.stateFailed');
    default:
      // ⛔ An unknown state — the code itself, not a silent translation: a client
      // and server mismatch must be visible (`data-state-known` below).
      return state;
  }
}

export function CollectionRunStateBadge({ state }: { readonly state: string }): JSX.Element {
  const known = Colors[state] !== undefined;

  return (
    <Badge
      size="sm"
      // Not `fit-content`: inside a table cell it still lets the column squeeze the word to "SUC…".
      miw="max-content"
      variant="light"
      color={Colors[state] ?? 'statusWarning'}
      data-state-known={String(known)}
    >
      {runStateLabel(state)}
    </Badge>
  );
}
