import { useEffect, useRef, type RefObject } from 'react';
import { notifications } from '@mantine/notifications';
import { closeNotificationButtonProps } from '@/shared/ui/a11yLabels';
import { t } from '@/shared/i18n';

/**
 * Reminder when leaving a document where results are stale and "Recalculate" was not pressed (decision of the person:
 * there is no auto-recalculation - the system remembers and reminds; the list itself is the block "Need recalculation" in "My tasks").
 *
 * ⛔ A toast only to someone who CAN recalculate (`canRecalculate`): otherwise it is a reminder of an action the role does not have.
 * ⚠ Fires on unmount of the page/panel, not on changing the sheet or period inside the document. Values
 * are read from a `ref` at the moment of leaving, not from the closure of the first render.
 *
 * ⛔ N3-08: the action bar (`DocumentActionBar`) sits under the page `AsyncBoundary`, which on a PERIOD change
 * (new `summary` query key) unmounts its content — and the hook in the bar reminded about "leaving" in the middle of a document.
 * So the owner of the reminder is the page itself (`useStaleResultsReminderHost`, alive while the document is open), and the bar
 * only reports the state to it (`host` as the fourth argument).
 */
export interface StaleReminderState {
  readonly stale: boolean;
  readonly canRecalculate: boolean;
}

const NothingToRemind: StaleReminderState = { stale: false, canRecalculate: false };

function remind(documentId: number, latest: StaleReminderState): void {
  if (!latest.stale || !latest.canRecalculate) return;

  notifications.show({
    id: `stale-results-${String(documentId)}`,
    color: 'statusWarning',
    message: t('document.staleResults.leaveReminder', { id: documentId }),
    closeButtonProps: closeNotificationButtonProps,
  });
}

/**
 * Page-level owner of the reminder: shows a toast only on leaving the document (page unmount
 * or another `documentId`). Returns the store the action bar reports the current state to.
 */
export function useStaleResultsReminderHost(documentId: number): RefObject<StaleReminderState> {
  const host = useRef<StaleReminderState>(NothingToRemind);

  useEffect(
    () => () => {
      remind(documentId, host.current);
      // The state belongs to THIS document: the next one does not inherit someone else's "stale".
      host.current = NothingToRemind;
    },
    [documentId],
  );

  return host;
}

/**
 * @param host Store of the page owner (`useStaleResultsReminderHost`): then the hook only reports the state, and
 *   the owner reminds. Without it the hook reminds itself - on its own unmount.
 */
export function useStaleResultsReminder(
  documentId: number,
  stale: boolean,
  canRecalculate: boolean,
  host?: RefObject<StaleReminderState>,
): void {
  const own = useRef<StaleReminderState>({ stale, canRecalculate });
  const latest = host ?? own;

  // ⚠ No dependency list: the owner resets the state on a document change, and the bar must report again even
  // when its values did not change.
  useEffect(() => {
    latest.current = { stale, canRecalculate };
  });

  useEffect(
    () => () => {
      if (host === undefined) remind(documentId, own.current);
    },
    [documentId, host],
  );
}
