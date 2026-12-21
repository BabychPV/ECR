import { readdirSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';

/**
 * DESIGN-doc-server-paging §6 R2 guard: the grid and the readers that moved to frame + pages never read the WHOLE slice again.
 *
 * Red when a source file of these paths:
 *  - reads or writes data under the exact full-slice key (`queryKeys.slices.one(…)` or a literal `['table-slice', id, period]`) with
 *    `getQueryData` / `setQueryData` / `getQueryState` / `fetchQuery` / `ensureQueryData` / `prefetchQuery` / `useQuery(ies)`;
 *    ⚠ prefix INVALIDATION of that key stays allowed (`invalidateQueries`/`refetchQueries`/`cancelQueries` re-read the frame and
 *    mark pages stale);
 *  - calls the whole-slice fetchers (`fetchTableSlice`, `fetchTableSliceRest`, `fetchTableSlicePaged`, `fetchTableSliceHead`) or
 *    `GET …/tables/{id}` / `…/tables/{id}/compact` without `?rows=` directly.
 * The old fetchers stay exported in `sliceFetch.ts` for API consumers; they are just not used here.
 */
const Root = path.resolve(process.cwd(), 'src');

/** The R2 inventory: the grid feature and every reader the design table names outside it. */
const Guarded = [
  'features/grid',
  'features/permits/history',
  'features/documents/issues',
];

/** Where the old fetchers live (definitions, not uses). */
const Exempt = new Set(['features/grid/sliceFetch.ts', 'features/grid/slicePaging.ts']);

function sources(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const full = path.join(dir, name);
    if (statSync(full).isDirectory()) return name === '__tests__' ? [] : sources(full);

    return /\.(ts|tsx)$/.test(name) && !/\.(test|spec)\.tsx?$/.test(name) ? [full] : [];
  });
}

/** Code without comments: a mention in an explanation is not a read. */
function codeOf(text: string): string {
  return text.replace(/\/\*[\s\S]*?\*\//g, '').replace(/(^|[^:'"`\\])\/\/.*$/gm, '$1');
}

const Calls = /\b(getQueryData|setQueryData|getQueryState|fetchQuery|ensureQueryData|prefetchQuery|useQuery|useQueries|useSuspenseQuery|invalidateQueries|refetchQueries|cancelQueries|removeQueries|resetQueries)\b/g;
const Reads = new Set(['getQueryData', 'setQueryData', 'getQueryState', 'fetchQuery', 'ensureQueryData', 'prefetchQuery', 'useQuery', 'useQueries', 'useSuspenseQuery']);
const FullKey = /queryKeys\.slices\.one\(|\[\s*'table-slice'\s*,\s*[\w.]+\s*,\s*[\w.]+\s*\]/g;
const WholeFetchers = /\b(fetchTableSlice|fetchTableSliceRest|fetchTableSlicePaged|fetchTableSliceHead)\s*\(/;
const WholeRoute = /\b(apiFetch|fetch)\s*(<[^>(]*>)?\(\s*`[^`]*\/tables\/\$\{[^}]+\}(\/compact)?`/;

/** Uses of the full key whose nearest preceding query-client call (≤ 300 chars back) is a data read, not an invalidation. */
function fullKeyReads(code: string): string[] {
  const found: string[] = [];
  for (const match of code.matchAll(FullKey)) {
    const at = match.index ?? 0;
    const before = code.slice(Math.max(0, at - 300), at);
    const calls = [...before.matchAll(Calls)];
    const nearest = calls[calls.length - 1]?.[1];
    if (nearest !== undefined && Reads.has(nearest)) found.push(code.slice(Math.max(0, at - 80), at + 40).replace(/\s+/g, ' '));
  }

  return found;
}

function scan(): { file: string; problem: string }[] {
  const found: { file: string; problem: string }[] = [];
  for (const dir of Guarded) {
    for (const file of sources(path.join(Root, dir))) {
      const relative = path.relative(Root, file).replaceAll('\\', '/');
      if (Exempt.has(relative)) continue;
      const code = codeOf(readFileSync(file, 'utf8'));
      for (const statement of fullKeyReads(code)) found.push({ file: relative, problem: `full-slice key read: ${statement.slice(0, 160)}` });
      if (WholeFetchers.test(code)) found.push({ file: relative, problem: 'whole-slice fetcher called' });
      if (WholeRoute.test(code)) found.push({ file: relative, problem: 'GET tables/{id} (whole slice) requested' });
    }
  }

  return found;
}

describe('paging guard (DESIGN §6 R2): no whole-slice reads in the grid paths', () => {
  it('no reader reads the full slice key or fetches the whole slice', () => {
    expect(scan()).toEqual([]);
  });

  it('the guard itself catches each form (self-check on synthetic code)', () => {
    expect(fullKeyReads('const s = queryClient.getQueryData<TableSliceDto>(queryKeys.slices.one(a, b));')).toHaveLength(1);
    expect(fullKeyReads("useQuery({ queryKey: ['table-slice', tableInstanceId, periodKey], queryFn })")).toHaveLength(1);
    expect(fullKeyReads('void queryClient.invalidateQueries({ queryKey: queryKeys.slices.one(a, b) });')).toHaveLength(0);
    expect(WholeFetchers.test('return fetchTableSlice(documentId, id);')).toBe(true);
    expect(WholeRoute.test('apiFetch<TableSliceDto>(`/api/v1/documents/${String(documentId)}/tables/${String(id)}`)')).toBe(true);
    expect(WholeRoute.test('apiFetch(`${base(documentId, tableInstanceId)}/compact?rows=${String(rows)}`)')).toBe(false);
    expect(WholeRoute.test('apiFetch<X>(`/api/v1/documents/${String(d)}/tables/${String(t)}/compact`)')).toBe(true);
  });
});
