import { useState } from 'react';

/**
 * The dialog "opening" number: grows every time `opened` becomes `true`.
 *
 * ⛔ Needed as the form `key`. A closed `Modal` unmounts its content only AFTER the
 * closing animation, and reopening within that window (Cancel → immediately
 * "New role") would pick up the same, still live form with the old draft
 * (audit pass 5, `SecurityPage.modalStaleData.test.tsx`).
 */
export function useOpenGeneration(opened: boolean): number {
  const [previous, setPrevious] = useState(opened);
  const [generation, setGeneration] = useState(0);

  if (opened !== previous) {
    setPrevious(opened);
    if (opened) setGeneration((current) => current + 1);
  }

  return generation;
}
