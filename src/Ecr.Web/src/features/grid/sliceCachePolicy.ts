import type { QueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';

/** How long a slice is considered fresh (`CL-02`: `staleTime` >= 5 min). */
const SliceStaleTime = 5 * 60_000;

/**
 * The slice cache policy: no refetch on window focus, freshness 5 min.
 *
 * ⛔ `refetchOnWindowFocus` is on by default, and on this
 * screen it costs the most: the operator checks numbers against Excel, returns
 * to the tab after 31 s - and every mounted slice (up to 91 per sheet)
 * is refetched at once. In those 31 s nothing changed in the document that they
 * themselves keep open.
 *
 * ⚠ A function, not a string inside `App.tsx`: the policy has to be tested, and
 * `App.tsx` drags in the router with all the pages. Here it is verified
 * on an empty `QueryClient` in about ten milliseconds.
 *
 * ⚠ Defaults by key PREFIX: they apply also to slices not yet in the cache -
 * i.e. they do not depend on whether `DocumentGrid` managed to mount.
 */
export function applySliceCachePolicy(client: QueryClient): void {
  client.setQueryDefaults(queryKeys.slices.all(), {
    staleTime: SliceStaleTime,
    refetchOnWindowFocus: false,
    // ⛔ PERF-16: the same for network reconnect. A VPN flicker would by default (`true`) refetch EVERY
    // mounted slice (up to 91) for ALL affected users at the same time. Freshness after a drop is provided by `changes` polling
    // (the "Updated by …" banner, 30 s) and the "Refresh" button.
    refetchOnReconnect: false,
    // ⛔ Perf: `replaceEqualDeep` (structural sharing, query-core 5.62.9) does `keys.includes(key)` for every key
    // of a flat map, i.e. O(n²): `cellPermissions` ~77 thousand keys on a Land sheet - 7-25 s of main-thread
    // freeze on EVERY slice refetch (and ~150 ms on every `setQueryData` in `onMutate`). The slice is replaced
    // as a whole anyway, and the referential stability of parts (`cellPermissions` etc.) is kept by `sliceApply`/`applyStylePatches`
    // via spread, so there is no need to compare content. It applies to `setQueryData` too (query options).
    structuralSharing: false,
  });
}

