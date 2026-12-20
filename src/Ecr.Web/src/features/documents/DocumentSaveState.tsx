import { useEffect, useRef, useState, useSyncExternalStore, type JSX } from 'react';
import { Anchor, Group, Text } from '@mantine/core';
import { hasSendablePending, subscribePending, usePendingCount } from '@/features/grid/pendingStore';
import { attentionRowCount, useTableAttention } from '@/features/grid/rowAttentionStore';
import { revealFirstHeldEdit } from '@/features/grid/settleEdits';
import { formatTime } from '@/shared/format/datetime';
import { formatCount } from '@/shared/format/plural';
import { t } from '@/shared/i18n';

const SilentStyle = {
  position: 'absolute',
  width: 1,
  height: 1,
  overflow: 'hidden',
  clip: 'rect(0 0 0 0)',
  whiteSpace: 'nowrap',
} as const;

/** What is known about the document for the save-state row. */
interface DocumentSaveStateProps {
  /** The sheet is not editable (state, period, archive): «Read-only» instead of «Saved». */
  readonly readOnly: boolean;
  /**
   * ✎ UAT 08.11 (d6): the page period — so that next to «Saved» we can speak about rows that need attention
   * (`features/grid/rowAttention.ts`). Unset — the state row is only about saving, as before.
   */
  readonly periodKey?: number | undefined;
  /**
   * ✎ doc-head-a2 (mockup A″, defect «the normal screams»): the document header shows the save state only when there is something to say —
   * unsaved or held edits, rows that need attention; «All changes saved» and «Read-only» — nothing.
   */
  readonly quiet?: boolean;
}

/**
 * Document save state IN WORDS next to the actions (UI-14; mockup
 * `docs/design/hybrid/screen-document.js`, `renderSave`: «Saved 14:03»,
 * «3 unsaved changes», «Read-only»).
 *
 * ⚠ The source is the store of unsaved edits of the DOCUMENT (`pendingStore.ts`), not the
 * indicator of a single grid: edits live until saved regardless of
 * which grid is mounted (`D14-12`), and the counter must be the same on any
 * sheet.
 *
 * ⛔ What is NOT invented here:
 * - the time «Saved HH:MM» — only the one when the unsaved really became empty in this
 *   tab; before the first save — «All changes saved» without a time (the client does not know the time of the
 *   last save before the page was opened);
 * - «not saved» — only when the edits are held by a server refusal
 *   (`hasSendablePending() === false`): autosave debounce is not a failure.
 *   The retry stays as the «Retry save» button next to the table (`DocumentGrid.tsx`),
 *   here — the «Show» link that leads to the first rejected cell.
 *
 * ⚠ `role="status"` + `aria-live="polite"`: the reader will announce the change in a pause, without
 * interrupting input.
 */
export function DocumentSaveState({ readOnly, periodKey, quiet = false }: DocumentSaveStateProps): JSX.Element | null {
  const count = usePendingCount();
  // ✎ UAT 08.11 (d6): «All changes saved» is true (there are no unsaved edits), but it stood next to a red
  // row without a single word — and read as a contradiction. The state row now also speaks about rows that need attention.
  const allAttention = useTableAttention();
  const attentionRows = periodKey === undefined ? 0 : attentionRowCount(allAttention, periodKey);
  const sendable = useSyncExternalStore(subscribePending, hasSendablePending, () => false);
  const [savedAt, setSavedAt] = useState<Date | null>(null);
  const previous = useRef(count);

  useEffect(() => {
    if (previous.current > 0 && count === 0) setSavedAt(new Date());
    previous.current = count;
  }, [count]);

  const held = count > 0 && !sendable;

  let text: string;
  let state: 'readOnly' | 'saved' | 'unsaved' | 'held';

  if (count > 0) {
    text = formatCount(count, 'document.saveState.unsaved');
    state = held ? 'held' : 'unsaved';
  } else if (readOnly) {
    text = t('document.saveState.readOnly');
    state = 'readOnly';
  } else {
    text = savedAt === null ? t('document.saveState.allSaved') : t('document.saveState.savedAt', { time: formatTime(savedAt) });
    state = 'saved';
  }

  // ⚠ An empty `role="status"` stays in place (the reader hears the appearance of «2 unsaved»), but without text and without space.
  const silent = quiet && (state === 'saved' || state === 'readOnly') && attentionRows === 0;

  return (
    <Group
      gap="xs"
      wrap="nowrap"
      role="status"
      aria-live="polite"
      data-testid="document-save-state"
      data-save-state={state}
      data-row-attention={attentionRows}
      data-silent={silent || undefined}
      // Quiet — out of flow and without space (like `VisuallyHidden`), but the live region stays in the accessibility tree.
      style={silent ? SilentStyle : undefined}
    >
      {!silent && (
        <Text
          size="xs"
          c={held ? 'statusError' : state === 'unsaved' && quiet ? 'statusWarning' : 'dimmed'}
          fw={held ? 500 : undefined}
          style={{ whiteSpace: 'nowrap' }}
        >
          {text}
          {held && ` · ${t('document.saveState.notSaved')}`}
        </Text>
      )}
      {attentionRows > 0 && (
        <Text size="xs" c="statusWarning" fw={500} style={{ whiteSpace: 'nowrap' }} data-save-attention="">
          {`· ${formatCount(attentionRows, 'grid.rowAttention.count')}`}
        </Text>
      )}
      {held && (
        <Anchor component="button" type="button" size="xs" onClick={() => revealFirstHeldEdit()}>
          {t('document.saveState.show')}
        </Anchor>
      )}
    </Group>
  );
}
