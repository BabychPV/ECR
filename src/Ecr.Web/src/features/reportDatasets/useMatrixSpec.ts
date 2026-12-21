import { useCallback, useDeferredValue, useEffect, useState } from 'react';

/**
 * The description the matrix is drawn from. Typing in fields draws the matrix from a deferred description (it is heavy: a row per
 * column), while a one-off action — Delete, paste, join removal, a column — must be visible at once, not after ~0.5 s
 * of deferred drawing with the old state. `markUrgent` is called together with such a change: until the next render the matrix
 * takes the FRESH description, as soon as the deferred value catches up with it — deferred again.
 */
export function useMatrixSpec<T>(spec: T): { readonly matrixSpec: T; readonly markUrgent: () => void } {
  const deferred = useDeferredValue(spec);
  const [urgent, setUrgent] = useState(false);
  useEffect(() => {
    if (urgent && deferred === spec) {
      setUrgent(false);
    }
  });
  const markUrgent = useCallback(() => setUrgent(true), []);
  return { matrixSpec: urgent ? spec : deferred, markUrgent };
}
