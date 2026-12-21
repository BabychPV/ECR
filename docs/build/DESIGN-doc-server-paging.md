# DESIGN: server-side paging of large document tables (handoff/paging, Step 1)

Draft for the coordinator, no code. Facts: `main` at `8f2e6325c` and the filter branches #1415/#1416/#1434/#1447/#1448.
Owner choices are marked **[Q-n]** with a recommended default.

## 0. Starting point

- Open today: `GET …/tables/{id}/compact?rows=100` (first screen, `HandlePageAsync`, keyset on `(Ordinal, Id)`), then the
  **whole slice** (`fetchTableSliceRest`; paged by 2 000 only from 20 000 rows). Edits, totals, filter, needs-input and
  selection all run on the whole `['table-slice', inst, period]` entry.
- The page path already reads only the page's cells (`ReadSliceOfRowsAsync`) and decides permissions per page
  (`SliceRowsDecisionsAsync`), but still reads the whole row list with key lookups (`GetRowsAsync`).
- Measured, full `TableSliceDto`: 26.8 MB / 6 500×62 → **≈4.2 KB/row, ≈68 B/cell**. Compact form was 46 % of full on a
  real-size table (9.5 → 4.4 MB) → **≈31 B/cell**. Server at 1 user: 2.2 s / 403 k cells ≈ **5.5 µs/cell**.

## 1. Paging shape

- **Position in a deterministic order, checked by a token** — not SQL `OFFSET`, not keyset only. RevoGrid jumps (scrollbar
  drag, Ctrl+End, go-to-issue) need random access; a keyset cursor cannot give it. The server already builds the ordered
  row list per request from an index-only read (§8), so `from..from+count` is an array slice and then a seek by page ids.
  Each response carries `rowsetToken` (hash of the ordered ids). A stale token gets the page for the **current** order +
  `rowsetChanged: true`; the client drops the old token's pages and re-reads the visible ones → no lost or duplicated row
  when rows change during scrolling or recalculation. `nextCursor` stays for sequential bulk reads.
- **Page size from a cell budget, not per template**: `pageRows = clamp(floor(6 000 / visibleColumns), 20, 2 000)`.
  6 000 cells ≈ 185 KB compact ≈ 33 ms server work, inside the 200 ms of `14-performance.md` §2 row 4. 62 columns → 96
  rows ≈ 3 dense screens. **[Q-1]**
- **Open = one request**, as today: frame + page 0. A table that fits in page 0 is complete — no threshold, no second call.
- **Prefetch**: on `viewportscroll` (idle 80 ms) the visible range is `floor(y / rowSize)` + viewport rows; fetch pages
  covering it ±1, plus one more in the scroll direction; ≤ 2 in flight per grid; pages that left are aborted; LRU of 12
  pages via `gcTime` → bounded client memory.
- **RevoGrid 4.11** (checked 4.11.0) virtualizes rendering but needs a full-length `source`. We pass length `totalRows`
  (or `matched`); unloaded rows point to one shared frozen placeholder (skeleton, not editable; ~80 KB of pointers at
  10 000 rows). An arriving page fills its slots in a copy of the array (~1 ms). Fixed `rowSize`. No upgrade, no plugin.

## 2. Filter and sort — **server evaluates, client keeps the result order** **[Q-2]**

| Option | Open bytes | Per Apply | At 1 000 users | Parity with #1415 |
|---|---|---|---|---|
| A. Client index (rowKey + all filterable values) | ≈ rows×cols×10 B (≈4 MB at 6 500×62) | 0 req | every open pays → breaks the rule | exact |
| A′. Same, lazily per filtered column | 0 | 1 per new column, rows×k×12 B | ok; sort/search over many columns pulls the table | exact |
| **B. Server query → ordered `rowKey` list** | 0 | **1** | rows×k cells read once; ≈100 KB response at 6 500 | C# port + golden fixture |
| B′. Server query + positional snapshot cached on server | 0 | 1 + 1/page | state per user/view, sticky nodes | as B |

- **Pick B**: stateless, open bytes constant, and its result (a frozen key list) is exactly what #1434 needs (§3).
- **0 round-trips per keystroke**: the bar applies on `Apply` (#1416); typing and the set-list search are local. A set
  filter's values come from one `GET …/columns/{code}/distinct` when the popover opens (value, label, count; top 500).
- **Small tables keep phase 1**: `totalRows ≤ pageRows` → every row is local and #1415 runs with 0 requests.
- **Semantics**: new `Ecr.Application/Documents/TableQuery/` ports `tableQuery.ts` 1:1 — kind by `dataType`, shown value
  (cell → calculated overlay → column default), rounding to `scale`, `decimal` not double, blank rules, hierarchy by
  `rowKind`/`parentRowKey`, text by `CompareInfo(uiLanguage)` IgnoreCase vs `Intl.Collator` (both ICU — verify the server
  is not in NLS/invariant mode), lookup sorted by label. The `tableQuery.matrix.test.ts` cases move to
  `tests/fixtures/table-query-matrix.json`, read by vitest **and** xUnit.
- **Unsaved edits**: `Apply` first waits for in-flight saves (`settleEdits`, ≤ 500 ms autosave); held edits keep the mark.
- `POST …/query { filters, sort }` — POST so filter values stay out of URLs/logs (#1416 review rule) →
  `{ viewToken, matched, total, rowKeys[], groups, totals }`.

## 3. Edits (keyed by `rowKey`; `PATCH /cells` unchanged, `BaseVersion` = row version)

- **Cell PATCH**: the edited row is on screen, so loaded. `applyPatchToSlice` → `applyPatchToPage` updates the single page
  entry holding the `rowKey` (client keeps a `rowKey → page key` map).
- **Paste / fill / copy across pages**: the target range is index-based in the current view. The client first
  **materializes** missing rows in one call (natural: `GET rows?from&count`; filtered: `POST rows/by-keys`; ≤ 2 000 per
  call, larger ranges chunked with the existing progress) → rowKey, `rowVersion`, permissions, defaults for every target;
  then the PATCH goes as today (`areaChunks`). The server still enforces permissions and versions.
- **Insert / delete row**: responses add `rowsetToken` + `position`. Natural view: old-token pages from `position` are
  removed and visible ones re-read. Filtered view: the key is appended/removed locally; the view stays frozen (#1416).
- **Hatch mark (#1434)**: after an edit the client runs the local #1415 predicate (`nonMatchingKeys`, pending included)
  over **loaded** rows only — the edited row is always loaded, so nothing is missed. Refresh = a new `POST …/query`.

## 4. Totals, formula rows, status, issues

- **Formula/total rows that depend on the whole table** (Balance/group rows, Formula/Calculated columns) are computed by
  the server recalculation and arrive as cell values in their pages; paging does not touch them.
- **Totals row** needs the whole table: the server sums the totalable columns only, through the same value pipeline.
  Natural view: lazy `GET …/totals` after page 0 (does not block first paint); filtered view: inside `POST …/query`.
  Own unsaved/just-saved edits are applied as `new − old` deltas with the existing BigInt arithmetic, so the total moves at
  once. This is the only whole-table read on open: one set-based query, constant response. **[Q-3]**
- **Recalc status / calc errors / out-of-window marks / formats** are per row in the handler; a page returns them for its
  rows. Table-level state stays in `GET …/tables/status`.
- **Issues / needs-input**: methodology inputs are already server-wide (`…/required-inputs`); the template
  `isRequired`-empty count that `needsInput.ts` derives from the slice moves there as `requiredEmpty { count, first ≤200 }`.
  Go-to-cell on an unloaded row: `GET …/rows/locate?rowKey=` → position (natural view) or `indexOf` in the key list.

## 5. Export

Unchanged: `POST /documents/{id}/export` is a server job over the whole document (`ExcelExporter`), never built from the
grid; #1416 already proves the filter does not reach it.

## 6. Cache and invalidation (one key per resource; prefix `['table-slice', inst, period]` kept)

| Key suffix after `['table-slice', inst, period]` | Resource | Written by |
|---|---|---|
| `'frame'` | columns, header groups, column-level maps, `totalRows`, `rowsetToken` | open (split from `/compact`) |
| `'page', viewToken, n` | rows of page `n` of one view (`rowset:<token>` or `query:<hash>`) | open (page 0), `rows`, `by-keys` |
| `'view', queryHash` | ordered key list, groups, totals of a filtered view | `POST …/query` |
| `'totals', viewToken` | natural-view totals | `GET …/totals` |

- `'table-slice-head'` is **removed** (same rows under a second key — the forbidden defect class).
- **Own PATCH**: `applyPatchToPage` + totals delta, no refetch; the view entry is **not** invalidated (frozen till Refresh).
- **Recalculation end**: `…/jobs/{id}/settle?tables=` takes `inst:viewToken:from:count` for visible windows and returns
  those pages (same `dataUpdateCount` guard). Else invalidate the prefix with `refetchType: 'active'`: only mounted frame,
  visible pages and totals refetch — ≤ ~5 requests whatever the size. Hidden grids keep `markSliceHidden`.
- **Others' changes** (`SheetChanges` poll), insert/delete: same prefix. `sliceAddressOf`/`isSliceKey` parse the longer
  keys, so `markDocumentPeriodStale` and the period helpers keep working.

## 7. Contract

- `GET …/compact?rows=N` stays the open call, adds `rowsetToken`.
- New: `GET …/tables/{id}/rows?from&count&rowset` and `POST …/rows/by-keys { rowKeys ≤ 2 000 }` →
  `CompactRowsPageDto { from, rows, permissions, formats, totalRows, rowsetToken, rowsetChanged }` (compact rows, no
  frame); `POST …/query`; `GET …/totals`; `GET …/columns/{code}/distinct`; `GET …/rows/locate`. Same permission path as
  the slice (View, visibility, table deny → same 404); a filter on an unreadable column → 422, never an oracle.
- `openapi.snapshot.json` + `schema.d.ts` regenerated last, in the commit of each endpoint and its consumer.
- **Old endpoints [Q-4]**: the grid stops using the full slice. No size threshold: a table within page 0 *is* complete,
  and that limit follows from the cell budget. Default: keep `GET tables/{id}` and `/compact` without `rows` for API
  tests/other consumers, deprecated for the grid; a guard test fails if `DocumentGrid` fetches the full slice again.

## 8. SQL and indexes

- **Row order**: `doc.TableRow` via `IX_TableRow_Live (PeriodKey, TableInstanceId) INCLUDE (RowKey) WHERE IsDeleted = 0`
  — covers `Id` (clustered key) + `RowKey`: index-only, no lookups. Order = `RowDef.Ordinal` from the metadata snapshot,
  then `Id`. The page path stops calling `GetRowsAsync` (key lookups on every row).
- **Page rows**: `RowVersion`, `IsOrphaned` for page ids only — PK `(PeriodKey, Id)` seek, one query.
- **Page cells**: existing `ReadSliceOfRowsAsync`, clustered `(PeriodKey, TableRowId, ColumnDefId)`, one set-based query;
  archive via `IX_arc_TableRow_Instance` / `IX_arc_CellValue_Row`. `NormalizedCellStore` is **not** changed.
- **Query / totals**: a new reader (new file) projects only the needed columns (`ColumnDefId IN (@cols)`) on the same
  clustered key; the calculated overlay runs only for projected Calculated columns.
- Every other per-slice read (styles, calc errors, overrides, marks) takes page ids; any whole-instance read left shows in
  the AC-P SQL trace and is fixed in PR 1. Target: page ≤ 10 SQL commands, constant in rows; open ≤ today's 26.
- **Migration: none required.** Optional **[Q-5]**: `IX_TableRow_Live INCLUDE (RowVersion, IsOrphaned)` to make
  `GetRowsAsync` covering — a migration token. Default: no; measure logical reads in AC-P first.

## 9. PR order after `COORDINATOR ANSWER`

1 server `rows`/`by-keys`/`rowsetToken`/index-only order + contract + AC-P ceiling test (300 = 6 500 rows) → 2 client
paging (keys, placeholders, prefetch, `applyPatchToPage`, settle windows, no `table-slice-head`) → 3 range
materialization, insert/delete remap, locate → 4 server query + golden fixture + `distinct`, #1434 over pages →
5 totals + `requiredEmpty`, load test 1/10/100 and e2e on 6 500 rows.
