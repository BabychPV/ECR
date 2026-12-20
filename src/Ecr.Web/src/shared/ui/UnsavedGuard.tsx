import { useCallback, useEffect, useRef, useState, type JSX } from 'react';
import { Button, Group, Modal, Text } from '@mantine/core';
import { useBlocker, type BlockerFunction } from 'react-router-dom';
import { t } from '@/shared/i18n';
import {
  flushUnsaved,
  hasUnsavedChanges,
  UnsavedSettleMs,
  unsavedCount,
} from '@/shared/ui/unsavedSources';

/**
 * Leaving a document with unsaved edits (`D14-12`, step 3; `D15` `UI-00`).
 *
 * The directive defines the behavior verbatim: "leaving a document — `useBlocker`
 * (react-router 7): first `flush()`, the dialog "there are unsaved changes" ONLY if
 * saving failed".
 *
 * ⛔ Exactly "only if it failed", not "always ask". A question on EVERY
 * navigation is not protection: a user who sees it twenty times a day
 * and answers "yes" twenty times will confirm data loss on the twenty-first
 * without reading. Autosave exists precisely so that there is no need to ask;
 * the dialog is kept for the single case where autosave did not cope
 * and a silent transition would really cost data.
 *
 * ⛔ Blocks only a change of PATH (`pathname`), not of the whole address. The document sheet
 * lives in the query string (`DocumentPage.tsx`: `useUrlState('sheet')`), so
 * switching a sheet is navigation from the router's point of view. Blocking it would mean
 * asking about saving on every sheet switch — exactly the behavior
 * the directive rejects in a separate paragraph ("punishes the user for speed"), and
 * exactly the defect (`W-02`) for which edits were moved into a
 * document-level store in the first place.
 *
 * ⚠ The component knows nothing about the grid or the document: the decision "there is something
 * to save" is made by registered sources (`unsavedSources.ts`;
 * the grid registers itself in `features/grid/autosave.ts`), and "save and
 * wait" is their `flush()`. So one instance for the whole application (in
 * `AppLayout`) covers any route where something is edited, and does not force
 * each page to invent its own exit.
 */

interface UnsavedGuardProps {
  /**
   * How long to wait for the save result before considering it failed.
   *
   * ⚠ The prop exists for tests: three seconds of real waiting in the suite
   * is three seconds per failure check. The product passes the default.
   */
  readonly settleTimeoutMs?: number;
}

export function UnsavedGuard({
  settleTimeoutMs = UnsavedSettleMs,
}: UnsavedGuardProps = {}): JSX.Element | null {
  /*
   * ⚠ `useCallback` with empty dependencies, not an inline arrow:
   * `useBlocker` re-registers the blocker in the router on EVERY change of
   * function identity (see its `useEffect` on `blockerFunction`). Data freshness
   * does not suffer from this — `hasUnsavedChanges()` reads the module store at
   * call time, not at declaration time.
   */
  const shouldBlock = useCallback<BlockerFunction>(
    ({ currentLocation, nextLocation }) =>
      hasUnsavedChanges() && currentLocation.pathname !== nextLocation.pathname,
    [],
  );

  const blocker = useBlocker(shouldBlock);
  const { state } = blocker;

  /** Saving on exit FAILED — the only reason to show the dialog. */
  const [saveFailed, setSaveFailed] = useState(false);

  /*
   * ⚠ The blocker is read through a `ref` because the decision is made AFTER `await`:
   * by then the `blocker` object from the closure would already be stale (the router
   * hands out a new one on each change of its state), and `proceed()` of a stale one is
   * a navigation that leads nowhere.
   */
  const blockerRef = useRef(blocker);
  useEffect(() => {
    blockerRef.current = blocker;
  });

  /*
   * ⚠ Waiting state. While saving is in progress, the router keeps navigation
   * blocked — and if the user presses again (another menu item, `Back`),
   * the router just moves the block to the NEW target without releasing the previous one.
   * A second `flush()` is not started: one is enough, it already
   * saves the WHOLE store, and two parallel ones would produce two `PATCH`es of the same cells.
   * When saving settles, `proceed()` goes where the user
   * clicked LAST — which is exactly what they expect.
   */
  const flushing = useRef(false);

  useEffect(() => {
    if (state !== 'blocked') {
      setSaveFailed(false);

      return;
    }

    if (flushing.current) return;
    flushing.current = true;

    void flushUnsaved(settleTimeoutMs).then((saved) => {
      flushing.current = false;

      // The user could have released the block themselves (`reset()`) while the request was in flight.
      if (blockerRef.current.state !== 'blocked') return;

      // ⛔ Here is the main point: saved — we leave SILENTLY, without any question.
      if (saved) blockerRef.current.proceed?.();
      else setSaveFailed(true);
    });
  }, [state, settleTimeoutMs]);

  if (!saveFailed) return null;

  const stay = (): void => {
    setSaveFailed(false);
    blockerRef.current.reset?.();
  };

  const leave = (): void => {
    setSaveFailed(false);
    blockerRef.current.proceed?.();
  };

  return (
    <Modal opened onClose={stay} title={t('unsaved.title')}>
      {/*
       * ⛔ `unsavedCount()`, not the `usePendingCount()` hook. The hook would subscribe the application
       * SHELL ITSELF to the store — and the store changes on every
       * keystroke in the grid, so the entire `AppLayout` would re-render
       * when typing a number into a cell. A snapshot is needed here, and exactly a snapshot:
       * while the dialog is on screen, nobody is editing anything.
       */}
      <Text size="sm">{t('unsaved.body', { count: unsavedCount() })}</Text>

      <Group justify="flex-end" mt="md">
        {/*
         * ⚠ Default focus is on the SAFE action (`data-autofocus`).
         * The dialog appears unexpectedly, in the middle of a navigation; `Enter` pressed
         * out of habit should leave the user with their data, not throw
         * them out with it.
         */}
        <Button variant="default" data-autofocus onClick={stay} data-testid="unsaved-stay">
          {t('unsaved.stay')}
        </Button>

        <Button color="statusError" onClick={leave} data-testid="unsaved-leave">
          {t('unsaved.leave')}
        </Button>
      </Group>
    </Modal>
  );
}
