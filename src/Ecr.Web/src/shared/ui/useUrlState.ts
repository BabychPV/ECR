import { useCallback, useLayoutEffect, useRef } from 'react';
import { useLocation, useNavigate, type Location } from 'react-router-dom';

type Updates = Record<string, string | number | null>;

/**
 * A query that this file's setters have already SENT but the tree has not yet rendered.
 *
 * ⛔ Not `setSearchParams((current) => …)`. In react-router 7.18 `current` is
 * `new URLSearchParams(searchParams)`, where `searchParams` is a `useMemo` over
 * `location.search` of the hook's LAST RENDER (`react-router/dist/development/
 * chunk-BV7QT456.mjs`, `useSearchParams`: `nextInit(new URLSearchParams(searchParams))`,
 * dependencies `[navigate, searchParams]`). A setter called before the re-render
 * (a listener registered once; a tree that `RouterProvider` updates in
 * `startTransition`; a second setter in the same handler) rebuilt
 * the query from the old snapshot and silently rolled back the just-changed parameter.
 *
 * ⚠ The key is the location OBJECT itself that the query was computed from (react-router keeps
 * its identity until the next transition). While the tree shows the same
 * location, the next setter builds from this query; as soon as the transition
 * is committed — from the new location. A different router (another test tab) has a different
 * location object, so a query from it does not leak here.
 */
let pending: { from: Location; search: string } | null = null;

/** Shared core of all setters: apply `updates` to the LIVE address in one transition. */
function useApplyUrlUpdates(): (updates: Updates) => void {
  const location = useLocation();
  const navigate = useNavigate();

  // ⚠ A ref, not a closure: the setter must see the last committed location,
  // even if the setter itself was captured several renders ago.
  const live = useRef({ location, navigate });
  useLayoutEffect(() => {
    live.current = { location, navigate };
  }, [location, navigate]);

  return useCallback((updates: Updates) => {
    const { location: current, navigate: go } = live.current;
    const base = pending !== null && pending.from === current ? pending.search : current.search;
    const next = new URLSearchParams(base);

    for (const [name, value] of Object.entries(updates)) {
      // ⚠ An empty value REMOVES the parameter rather than writing `?code=`: an address
      // with empty tails accumulates them and becomes unreadable after three
      // filter changes.
      if (value === null || value === '') {
        next.delete(name);
      } else {
        next.set(name, String(value));
      }
    }

    const search = `?${next.toString()}`;
    pending = { from: current, search };
    go(search, { replace: true });
  }, []);
}

/**
 * The user's selection lives **in the page address** (`FR-14.29`).
 *
 * ⛔ Not in `useState`. The selected period, reference list, project, tab — these are what
 * a person wants to send to a colleague ("look at this") and what they
 * come back to tomorrow. In local state all of it vanishes on reload,
 * and the link leads to an empty screen asking to select something again.
 *
 * ⚠ `replace: true` is deliberate: a filter change does NOT add a history entry.
 * Otherwise "Back" after ten filter refinements would step back ten times through
 * the previous value instead of leaving the page.
 */
export function useUrlState(
  name: string,
): [string | null, (value: string | null) => void] {
  const location = useLocation();
  const apply = useApplyUrlUpdates();

  const set = useCallback(
    (value: string | null) => {
      apply({ [name]: value });
    },
    [name, apply],
  );

  const params = new URLSearchParams(location.search);
  return [params.get(name), set];
}

/** The same for a numeric parameter. */
export function useUrlNumber(name: string): [number | null, (value: number | null) => void] {
  const [raw, setRaw] = useUrlState(name);

  const set = useCallback(
    (value: number | null) => {
      setRaw(value === null ? null : String(value));
    },
    [setRaw],
  );

  // ⚠ A non-numeric value in the address is treated as absent, not as `NaN`:
  // the address is edited by hand, and `?periodKey=abc` must not break the screen.
  //
  // ⛔ Audit 2026-09-16 §10.8: an EMPTY value (`?periodKey=`, and also
  // `?periodKey=%20`) must also be read as absent. `Number('')` gives `0` —
  // finite and plausible — and the `Number.isFinite` check below
  // let it through as a real period. The consequence is silent: `urlPeriod ??
  // currentPeriodKey()` (`DocumentPage.tsx`) saw `0`, not `null`, so
  // the default did not kick in and the whole screen worked on period 0 — the same
  // symptom as `A7-28` ("validation silently ran on period 0, answering
  // "no errors""), only from the address side.
  const trimmed = raw === null ? null : raw.trim();
  const parsed = trimmed === null || trimmed.length === 0 ? Number.NaN : Number(trimmed);

  return [Number.isFinite(parsed) ? parsed : null, set];
}

/**
 * Update of SEVERAL address parameters in ONE transition.
 *
 * ⛔ UI audit, lane 3: two separate calls of a `useUrlState` setter in one
 * handler (for example, `setPeriodKey(value)` immediately followed by `setCursor(null)`)
 * used NOT to compose: the second built the query from the snapshot from BEFORE the first and silently
 * rolled it back (see `pending` at the top of the file). The consequence in `DocumentsPage.tsx` —
 * the "Period" field took the value on screen, but no query saw
 * `periodKey` in the address. Now separate setters compose, but a single transition
 * is still cleaner: one address change instead of several consecutive `replace`s. When
 * more than one parameter must change in one action — use this hook.
 */
export function useUrlParamsSetter(): (updates: Updates) => void {
  return useApplyUrlUpdates();
}
