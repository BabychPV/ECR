# DESIGN: server-side paging of large document tables (handoff/paging, Step 1)

Rev 2, after COORDINATOR REVIEW — RETURNED on #1453. Facts: `main` @ `8f2e6325c`, filter branches #1415/#1416/#1434/
#1447/#1448. Owner decisions 21.12 are marked as such. R1–R10 tag the review items.

## 0. Starting point

- Open today: `/compact?rows=100` (keyset on `(Ordinal, Id)`), then the **whole slice** (`fetchTableSliceRest`).
  Everything else reads the whole `['table-slice', inst, period]` entry (§6 inventory).
- The page path already reads only page cells (`ReadSliceOfRowsAsync`) and decides per page (`SliceRowsDecisionsAsync`),
  but reads the whole row list with key lookups (`GetRowsAsync`).
- Measured, full DTO: 26.8 MB / 6 500×62 → ≈68 B/cell; compact = 46 % of full → **≈31 B/cell**; **≈5.5 µs/cell** at 1 user.

## 1. Paging shape (accepted)

- **Position in a deterministic order + `rowsetToken`** (hash of ordered ids); no SQL `OFFSET`, no keyset-only (RevoGrid
  jumps need random access). A stale token gets the page for the current order + `rowsetChanged: true`. `nextCursor` stays.
- **Cost per page request is O(rows), stated (R9)**: the ordered id list and the token are rebuilt from all live rows
  on every `rows?from` call — an index-only read (§8), ≈40 B/row, a few ms at 6 500. SQL commands and response bytes are
  flat; logical reads grow with rows. AC-P reports page p95 + logical reads at 300 / 6 500 / 10 000 rows. A server cache
  of the order is out of scope unless those numbers require it.
- **Page size**: `pageRows = clamp(floor(CellBudget / visibleColumns), Min, Max)`, all from Options
  `Documents:Paging:{CellBudget=6000, MinRows=20, MaxRows=2000}`, exposed in the frame. 6 000 cells ≈ 185 KB, ≈33 ms.
- **Open = one request** (frame + page 0). A table that fits in page 0 is complete.
- **Prefetch**: `viewportscroll` (idle 80 ms) → visible range ±1 page + 1 ahead; ≤ 2 in flight; aborted when left; LRU 12
  pages via `gcTime`.
- **RevoGrid 4.11 (owner decision 21.12)**: full-length `source`; unloaded rows = one shared grey placeholder, not editable
  until loaded, filled within ≤ 0.2 s (page p95 ≤ 200 ms, §2.0 row 4, in AC-P); scrolling is never blocked. Fixed `rowSize`.

## 2. Filter and sort — on tables over one page: server on «Apply», 1 request, fixed until «Refresh» (owner decision 21.12)

- One `POST …/query { filters, sort }` per Apply, 0 per keystroke (bar applies on `Apply`, #1416); POST keeps filter values
  out of URLs. → `{ viewToken, matched, total, rowKeys[], groups, totals, watermark }`. `Apply` first waits for in-flight
  saves (`settleEdits`).
- **Small tables** (`totalRows ≤ pageRows`): #1415 runs locally, 0 requests. Large tables: C# port in
  `Ecr.Application/Documents/TableQuery/` (kind by `dataType`; shown value = cell → calculated overlay → default; `scale`
  rounding; `decimal`; blanks; hierarchy by `rowKind`/`parentRowKey`; `CompareInfo(uiLanguage)` IgnoreCase vs
  `Intl.Collator`, both ICU; lookup by label).
- **Two engines, one gate (R10)**: `tests/fixtures/table-query-matrix.json` is read by vitest **and** xUnit in the same
  PR 4; each suite fails on a case it does not run, so a new case without the C# side is red. Plus a threshold test: the
  same synthetic table at `pageRows − 1` (client) and `pageRows + 1` rows (server) gives an identical result order.
- **Read masking (R3)**: `query`, `totals`, `distinct` and `matched`/`groups` counts use the **same per-cell view mask as
  the page** (column Deny per period/row, owner-scope masking, hidden cells — the `SliceRowsDecisionsAsync` /
  `OwnerScopeMask` path). A masked cell is treated as absent: it does not take part in the predicate, sort, totals,
  distinct values or counts; a filter/sort on a wholly unreadable column → 422. AC-D test: a user with a masked column or
  row gets the same `matched`, order, totals and distinct values as if those cells were blank.
- **Set filter `distinct` (R8, owner decision 21.12)**: first N (value, label, count), N = Options `Documents:Paging:
  DistinctCap`; returns `truncated` + `totalDistinct` (M). Note «showing N of M, refine by search» — new UiString key
  en/ru/kz in the PR 4 seed feature file. The local list search works over the returned values.

## 3. Edits (keyed by `rowKey`; `PATCH /cells` unchanged)

- **Cell PATCH**: the edited row is loaded; `applyPatchToPage` updates the one page entry holding the `rowKey`.
- **Materialize before writing**: paste / fill / copy ranges, restored edits and held edits whose row is not loaded get
  rowKey, `rowVersion`, permissions and defaults from one `POST rows/by-keys` (filtered or by key) or `GET rows?from&count`
  (≤ `MaxRows` each, chunked with the existing progress), then the PATCH goes as today.
- **Insert / delete**: responses add `rowsetToken` + `position`; natural view drops old-token pages from `position`;
  filtered view appends/removes the key locally (frozen till Refresh).
- **Hatch mark (R4)**: the #1434 non-matching set lives in **per-view state keyed by `rowKey`**
  (`['table-slice', inst, period, 'view', queryHash]`, never LRU-evicted while the view is mounted), not in page entries.
  After an edit the local predicate runs on the edited row and the result is merged into that set; a re-fetched page reads
  the mark from it. Refresh clears it. Test: edit out of filter, scroll 13+ pages away and back → hatch still there.

## 4. Totals, formula rows, status, issues

- Formula/total rows (Balance/group rows, Formula/Calculated columns) come from the server recalculation as cell values.
- **Totals**: the server sums the totalable columns through the same value pipeline and mask. Natural view: own
  request right after the first screen (owner decision 21.12); filtered view: in `POST …/query`.
  **Watermark (R5)**: every totals response carries `watermark` = max row version of the instance at read time. The
  client keeps own-edit deltas (`new − old`, BigInt) with the row version the PATCH returned, adds only deltas newer than
  the current watermark, and drops older ones when a newer totals response lands. Test: edit, totals refetch in flight,
  response arrives → the edit is counted exactly once.
- Recalc status / calc errors / marks / formats: per row in the page; table state stays in `GET …/tables/status`.
- **Needs-input**: template `isRequired`-empty moves to `…/required-inputs` as `requiredEmpty { count, first ≤ 200 }`.
- **Issues panel D-584 (R1)**: `namesFrom` (`useDocumentIssues.ts:256-275`) stops reading the slice. Column header from
  the `'frame'` entry (frame is small, read even for unopened tables via `/compact?rows=0`); row label and **position**
  from the server: the issues DTO gains `rowLabel` + `rowPosition` (natural order), filled in bulk by the issues handler
  through the same order builder as `rows/locate`. Go-to-cell: `rows/locate?rowKey=` → page → scroll.

## 5. Export — unchanged (server job, never built from the grid).

## 6. Cache and invalidation (one key per resource under `['table-slice', inst, period]`)

| Suffix | Resource | Written by |
|---|---|---|
| `'frame'` | columns, header groups, column maps, paging Options, `totalRows`, `rowsetToken` | open; `/compact?rows=0` |
| `'page', viewToken, n` | rows of page `n` of one view | open (page 0), `rows`, `by-keys` |
| `'view', queryHash` | ordered keys, groups, totals, hatch set (§3) | `POST …/query`, local edits |
| `'totals', viewToken` | natural-view totals + watermark | `GET …/totals` |

`'table-slice-head'` is removed (same rows under a second key).

- **One source of truth (R7)**: `'frame'` owns `totalRows` and `rowsetToken`. Any page response with `rowsetChanged`
  writes them into the frame (`setQueryData`) before its rows are stored; the grid's `source` length reads only the
  frame, so frame and pages never disagree. Frame alone is refetched by `/compact?rows=0` (frame without rows) — the
  frame query's own `queryFn`; open seeds frame + page 0 from one response.
- **Own PATCH**: `applyPatchToPage` + totals delta; no refetch; the view entry is not invalidated.
- **Recalculation end (R6)**: `settle?tables=inst:viewToken:from:count` returns the visible pages (same
  `dataUpdateCount` guard), then `invalidateQueries(prefix, { refetchType: 'none' })` for **every non-settled** page and
  totals key, so a cached off-screen page is re-read on scroll-back. Without settle: prefix invalidation,
  `refetchType: 'active'`. AC-D test: recalculation, scroll back to a cached page → new values.
- Others' changes (`SheetChanges`), insert/delete: same prefix. `sliceAddressOf`/`isSliceKey` parse the longer keys.

**Whole-slice readers today (R2)** — all move in PR 2:

| Reader | Needs | New source |
|---|---|---|
| `DocumentGrid.tsx` | rows, columns, maps | frame + pages + view |
| `autosave.ts` (`cachedSlice`, invalidate) | `rowVersion`, columns of held edits | page entry by rowKey; missing row → `by-keys`; invalidate prefix |
| `cellPatchRequest.ts` | base `rowVersion`, apply response | page entry by rowKey (`applyPatchToPage`); missing → `by-keys` |
| `RestoreEditsBanner.tsx` | versions + cells of rows with unsaved edits (may be unloaded) | `by-keys` for the edited rows before the PATCH |
| `useCellStyles.ts` | optimistic style patch | `setQueryData` on affected page entries only |
| `CellSplitDialogHost.tsx` | one row + one column | page entry, else `by-keys [rowKey]`; column from frame |
| `HeaderSplitDialog.tsx` (`useLineSlices` **fetches the full slice**) | row names, versions, units of the lines | `by-keys` for the lines' rows + frame |
| `RowPermitSection.tsx` | column type | frame |
| `useDocumentIssues.ts` (`namesFrom`) | label, position, header | issues DTO + frame (§4) |
| `sliceApply.ts`, `sliceCache.ts` | apply / invalidate / settle | page-aware versions (§6) |

A guard test fails if any of these reads the full slice key or `GET tables/{id}` again.

## 7. Contract

- `GET …/compact?rows=N` = open (adds `rowsetToken`, paging Options); `rows=0` = frame only.
- New: `GET …/rows?from&count&rowset`, `POST …/rows/by-keys` → `CompactRowsPageDto { from, rows, permissions, formats,
  totalRows, rowsetToken, rowsetChanged }`; `POST …/query`; `GET …/totals`; `GET …/columns/{code}/distinct`;
  `GET …/rows/locate`; issues DTO + `rowLabel`, `rowPosition`. Same permission path as the slice (404 for hidden).
- `openapi.snapshot.json` + `schema.d.ts` regenerated last, in the commit of each endpoint and its consumer.
- Old full endpoints stay for API consumers; the grid never uses them (guard test, coordinator decision).

## 8. SQL and indexes (accepted: no migration)

- Row order: `IX_TableRow_Live (PeriodKey, TableInstanceId) INCLUDE (RowKey) WHERE IsDeleted = 0` — covers `Id` + `RowKey`,
  index-only; order = `RowDef.Ordinal` (metadata snapshot) then `Id`. The page path stops using `GetRowsAsync`.
- Page rows: `RowVersion`, `IsOrphaned` for page ids — PK `(PeriodKey, Id)` seek. Page cells: `ReadSliceOfRowsAsync`
  on clustered `(PeriodKey, TableRowId, ColumnDefId)`; archive via `IX_arc_*`. `NormalizedCellStore` is not changed.
- Query / totals / distinct: a new reader (new file) projects only the needed columns on the same clustered key.
- Other per-slice reads take page ids; leftovers show in the AC-P SQL trace. Target: page ≤ 10 commands, open ≤ 26.
- If the order read is not index-only in AC-P, come back with numbers before asking for a migration token.

## 9. PR order (accepted)

1 server `rows`/`by-keys`/`rowsetToken`/order + contract + AC-P (300 / 6 500 / 10 000: commands, bytes, reads, p95) →
2 client paging + **R1, R2, R7, R4 state, R6, guard test** → 3 materialization, insert/delete, locate →
4 server query + **R3 masking, R8 distinct, R10 gate + threshold test**, #1434 over pages → 5 **R5 totals watermark**,
`requiredEmpty`, load test 1/10/100, e2e on 6 500 rows.
