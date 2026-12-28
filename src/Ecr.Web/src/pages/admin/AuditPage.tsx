import { Suspense, useEffect, useMemo, useRef, useState, type JSX } from 'react';
import {
  Badge,
  Button,
  Checkbox,
  Group,
  SegmentedControl,
  Select,
  Skeleton,
  Text,
  TextInput,
} from '@mantine/core';
import type { CellChangePage } from '@/api/types';
import { parseAuthorParam, useAuthorKeys, useAuthorOptions } from '@/features/audit/authorOptions';
import { columnOptions, useChangedColumns, useDocumentOptions, type FilterOption } from '@/features/audit/filterOptions';
import { CellChangesTable, originLabel } from '@/features/audit/CellChangesTable';
import { AuditExportButton } from '@/features/audit/AuditExportButton';
import { useAuditSort } from '@/features/audit/auditSort';
import {
  archiveWindow,
  cellChangeOrigins,
  cellChangesQuery,
  fetchCellsExport,
  isSingleCell,
} from '@/features/audit/api';
import { useCellChangePages } from '@/features/audit/journalPages';
import { InfiniteListFooter } from '@/features/common/infiniteList/InfiniteListFooter';
import { mergePages } from '@/features/common/infiniteList/mergePages';
import { FilterHints, FilterInline, FilterRow, readerOnlyDescription } from '@/shared/ui/FilterBar';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { keepPartOption } from '@/shared/ui/listPart';
import { PageHeader } from '@/shared/ui/PageHeader';
import { useDebouncedFilter } from '@/shared/ui/useDebouncedFilter';
import { useFieldDraft } from '@/shared/ui/useFieldDraft';
import { useUrlNumber, useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import { t } from '@/shared/i18n';
import { todayDateOnly } from '@/shared/format';
import { InlineNotLoaded, lazyPart, PanelNotLoaded } from '@/shared/ui/lazyPart';
import { claimPartFailure } from '@/shared/ui/partFailures';

export { auditValueText } from '@/features/audit/CellChangesTable';

/** A1-02: the date field is behind `import()` (`D-132`), the same technique as `DocumentHeaderPanel`. */
const DateOnlyInput = lazyPart(async () => ({
  default: (await import('@/shared/dates/DateInputWithStyles')).DateOnlyInput,
}), InlineNotLoaded);

/*
 * The "Structure" and "Security" tabs as lazy chunks (D-132, route budget of `AuditPage`): opened by a click on
 * the switcher (or by the `?view=` address), while the cell log, with which the page opens, does not need them.
 *
 * ⚠ "Export" and the structure change log are under ONE `Suspense` boundary: React shows them together when both
 * chunks arrive, so the button does not appear above an empty place and does not shift the log that arrives after.
 *
 * ⚠ Chunks are preloaded as soon as the cell log arrives (`preloadAuditTabs`) - switching a tab does not wait for the network.
 */
const loadStructureChangesPanel = () => import('@/features/audit/StructureChangesPanel');
const loadStructureExportButton = () => import('@/features/audit/StructureExportButton');
const loadSecurityEventsPanel = () => import('@/features/audit/SecurityEventsPanel');

const StructureChangesPanel = lazyPart(async () => ({
  default: (await loadStructureChangesPanel()).StructureChangesPanel,
}), PanelNotLoaded);
const StructureExportButton = lazyPart(async () => ({
  default: (await loadStructureExportButton()).StructureExportButton,
}), InlineNotLoaded);
const SecurityEventsPanel = lazyPart(async () => ({
  default: (await loadSecurityEventsPanel()).SecurityEventsPanel,
}), PanelNotLoaded);
const loadWorkflowEventsPanel = () => import('@/features/audit/WorkflowEventsPanel');
const WorkflowEventsPanel = lazyPart(async () => ({
  default: (await loadWorkflowEventsPanel()).WorkflowEventsPanel,
}), PanelNotLoaded);

/** Chunks of the "Structure"/"Security" tabs - in advance, so the switcher does not wait for the network. */
function preloadAuditTabs(): void {
  void loadStructureChangesPanel().catch(claimPartFailure);
  void loadStructureExportButton().catch(claimPartFailure);
  void loadSecurityEventsPanel().catch(claimPartFailure);
  void loadWorkflowEventsPanel().catch(claimPartFailure);
}

/**
 * Cell change log (`FR-6.13`).
 *
 * ⛔ There was no screen: the `Security.ViewAudit` right was granted to roles, the endpoint
 * worked - but viewing the log through the interface was impossible. That is,
 * the answer to "who changed this number" existed and was unreachable, and this is
 * the main question for which audit is kept at all.
 *
 * ⛔ The time window is **mandatory**. The table is partitioned by `ChangedAt`, and a query
 * without a window would go across all partitions - on a multi-year log that is not "slow"
 * but "server busy". So the date fields are filled by default with the last
 * week, not empty.
 *
 * ⚠ The log is **read-only**: neither editing nor deletion is here and will not
 * be. A log that can be edited is not evidence.
 *
 * ⛔ `BE-03`: filters `author`/`origin`/`lateOnly` and the cell address
 * (`rowKey` + `columnDefId`). Before this the log could only do "document by window",
 * i.e. for the question "who changed THIS number" one had to scroll thousands of rows -
 * and that is the main question for which audit is kept.
 *
 * ⚠ Document + row + column together are the history of ONE cell, and the server
 * accepts it under a different right (`Document.View` instead of `Security.ViewAudit`) and
 * with a wider window (13 months instead of 92 days, `D15-16`). The same screen, the
 * same reading - a different access boundary, and it is expressed by the filter ITSELF, not by
 * a separate route.
 */
export function AuditPage(): JSX.Element {
  const [from, setFrom] = useUrlState('from');
  const [to, setTo] = useUrlState('to');
  const [documentId, setDocumentId] = useUrlNumber('documentId');
  const [rowKey, setRowKey] = useUrlState('rowKey');
  const [columnDefId, setColumnDefId] = useUrlNumber('columnDefId');
  // ✎ fx-admin-polish-2 (AC-3): the address holds the author key, not the number (`?author=9` is still read).
  const [authorParam, setAuthorParam] = useUrlState('author');
  const { idToKey, keyToId } = useAuthorKeys();
  const parsedAuthor = parseAuthorParam(authorParam);
  const author = parsedAuthor.id ?? (parsedAuthor.key === null ? null : (keyToId.get(parsedAuthor.key) ?? null));
  const setAuthor = (id: number | null): void => setAuthorParam(id === null ? null : (idToKey.get(id) ?? String(id)));
  const [origin, setOrigin] = useUrlState('origin');
  const [lateOnly, setLateOnly] = useUrlState('lateOnly');
  const [view, setView] = useUrlState('view');
  // ⛔ Order is server-side and in the address (`?sort=`), shared across tabs; by default newest first.
  const [sort, setSort] = useAuditSort();
  const setParams = useUrlParamsSetter();

  const fromDate = from ?? isoDaysAgo(7);
  const toDate = to ?? isoDaysAgo(0);

  /*
   * ⛔ Input fields show their OWN value (`useFieldDraft`), not the address:
   * the address is derived from the field and does not write to it while it is focused. Live
   * stand (2026-09-24, processor 4x, 5 of 5): "Row key", driven by the value from the
   * address, when typing `R12345` left `"R"` or `"5"` - navigation
   * is applied by a transition, the address lags, and React returned the old
   * value to the field between keystrokes. An external change ("Reset" button,
   * navigation) is accepted when the field is not focused.
   */
  const fromField = useFieldDraft(fromDate);
  const toField = useFieldDraft(toDate);
  const rowKeyField = useFieldDraft(rowKey ?? '');
  const [documentSearch, setDocumentSearch] = useState('');
  const appliedDocumentSearch = useDebouncedFilter(documentSearch);

  /*
   * ⛔ Fields typed from the keyboard go into the request AFTER a pause
   * (`useDebouncedFilter`): typing `R12345` in "Row key" gave six requests
   * against the partitioned log instead of one. Field and address - immediately.
   * Dates, "Origin" and "Late only" are a discrete choice, nothing to wait for.
   */
  const appliedDocumentId = useDebouncedFilter(documentId);
  const appliedRowKey = useDebouncedFilter(rowKey);
  const appliedColumnDefId = useDebouncedFilter(columnDefId);
  const appliedAuthorParam = useDebouncedFilter(authorParam);
  const appliedAuthor = parseAuthorParam(appliedAuthorParam);

  /*
   * ⛔ "Row key"/"Column" without "Document" do NOT go into the request: the server answers such a
   * request with a guaranteed `422 ECR-REQ-0422` (the row key is unique
   * only within a document). The fields stay active - a person may type
   * them before the document, and the value from the address is not hidden - and the reason
   * is shown by the highlighted explanation `audit.cellHint` under the filter row.
   */
  const cellNeedsDocument = appliedDocumentId === null;
  const cellWithoutDocument =
    documentId === null && ((rowKey !== null && rowKey.length > 0) || columnDefId !== null);

  const applied = {
    from: fromDate,
    to: toDate,
    documentId: appliedDocumentId,
    rowKey: cellNeedsDocument ? null : appliedRowKey,
    columnDefId: cellNeedsDocument ? null : appliedColumnDefId,
    author: appliedAuthor.id,
    authorKey: appliedAuthor.key,
    origin,
    lateOnly: lateOnly === 'true',
    sort,
    limit: 100,
  };

  // ✎ W-3b (PO decision 11.11): the cursor is a `useInfiniteQuery` page parameter; the key is the APPLIED filter without the cursor,
  // so a new result set starts from the first page in the same render as the new filter (previously `useFilterCursor`).
  const listKey = cellChangesQuery(applied);

  // ⚠ `BE-16`: the second tab is the structure change log. The tab lives in the address
  // (`?view=structure`), because the address is what a person sends to a colleague. The cell log
  // is NOT requested on it: an extra query across partitions for an invisible table.
  const structure = view === 'structure';
  // FR-5.24: the third tab is the security event log (`?view=security`), for the same reasons.
  const security = view === 'security';
  // Approval event log (`?view=workflow`): `wf.ApprovalEvent` - submission, approval, rejection, return.
  const workflow = view === 'workflow';
  const other = structure || security || workflow;
  const changes = useCellChangePages(applied, !other);
  const cellPage = useMemo(() => mergePages(changes.data?.pages), [changes.data]);

  // ⛔ `R-18`: the previous page stays on screen while the new one is on its way. Previously every
  // applied filter debounce put a skeleton in place of the table and rebuilt it
  // anew - exactly these frames gave the typing delay of up to 117 ms. Failure and first
  // load are shown as before.
  const shownChanges = useLastData(cellPage, changes.error === null || changes.isFetchNextPageError);

  // The cell log arrived - the page is already shown, so tab chunks can be pulled (see `preloadAuditTabs`).
  const changesArrived = changes.data !== undefined;
  useEffect(() => {
    if (changesArrived) preloadAuditTabs();
  }, [changesArrived]);

  /**
   * ⚠ The cursor is reset on EVERY filter change - it marks a position in
   * a specific result set, and page 5 of the previous filter is not page 5
   * of the new one. Without this a filter change would give an empty page instead of the first
   * results, and that would read as "nothing found".
   */
  const single = isSingleCell(applied);

  // ✎ AC-11: labels of just-chosen items - the field does not show "#id" while the log reloads with the new filter.
  const [picked, setPicked] = useState<Record<'document' | 'column' | 'author', FilterOption | null>>({
    document: null,
    column: null,
    author: null,
  });
  const authorOptions = useAuthorOptions(cellPage?.items, author, picked.author);
  const documentOptions = useDocumentOptions(appliedDocumentSearch, cellPage?.items, documentId, picked.document);
  // ✎ AC-8: document columns changed within the window come from the server, not only from the loaded log pages.
  const changedColumns = useChangedColumns(fromDate, toDate, documentId, !other);
  const columnChoices = columnOptions(cellPage?.items, documentId, columnDefId, picked.column, changedColumns);

  return (
    <>
      <PageHeader
        title={t('audit.title')}
        actions={
          <FilterRow>
            <FilterInline>
              <SegmentedControl
                aria-label={t('audit.title')}
                value={structure ? 'structure' : security ? 'security' : workflow ? 'workflow' : 'cells'}
                onChange={(value) =>
                  setView(value === 'structure' || value === 'security' || value === 'workflow' ? value : null)
                }
                data={[
                  { value: 'cells', label: t('audit.viewCells') },
                  { value: 'structure', label: t('audit.viewStructure') },
                  { value: 'security', label: t('audit.viewSecurity') },
                  { value: 'workflow', label: t('audit.viewWorkflow') },
                ]}
              />
            </FilterInline>
            <Suspense fallback={<Skeleton height="var(--ecr-ctl-height)" width={140} />}>
              <DateOnlyInput
                size="xs"
                label={t('audit.from')}
                value={fromField.value}
                onFocus={fromField.onFocus}
                onBlur={fromField.onBlur}
                onChange={(value) => {
                  fromField.setValue(value);
                  setFrom(value);
                }}
              />
            </Suspense>
            <Suspense fallback={<Skeleton height="var(--ecr-ctl-height)" width={140} />}>
              <DateOnlyInput
                size="xs"
                label={t('audit.to')}
                value={toField.value}
                onFocus={toField.onFocus}
                onBlur={toField.onBlur}
                onChange={(value) => {
                  toField.setValue(value);
                  setTo(value);
                }}
              />
            </Suspense>

            {/* ✎ audit-filters-live AC-9 (human decision 26.11): "Clear filters" is in the header, on EVERY tab, and clears
                EVERYTHING together: document, dates (back to the default window), cell address, origin, author, "Late" and the
                tab filters (entity type, event type, action, author). The tab and order stay.
                ⛔ ONE navigation for all parameters: two synchronous `setSearchParams` in one tick lose both changes
                (`useUrlParamsSetter`). */}
            <FilterInline>
              <Button
                variant="subtle"
                data-audit-clear-filters=""
                onClick={() => {
                  setDocumentSearch('');
                  setParams({
                    from: null,
                    to: null,
                    documentId: null,
                    rowKey: null,
                    columnDefId: null,
                    author: null,
                    origin: null,
                    lateOnly: null,
                    entityType: null,
                    eventType: null,
                    action: null,
                    changedBy: null,
                  });
                }}
              >
                {t('audit.reset')}
              </Button>
            </FilterInline>
          </FilterRow>
        }
      />

      {structure && (
        <Suspense fallback={null}>
          <StructureExportButton from={fromDate} to={toDate} />
          <StructureChangesPanel key={`${fromDate}:${toDate}`} from={fromDate} to={toDate} />
        </Suspense>
      )}
      {security && (
        <Suspense fallback={null}>
          <SecurityEventsPanel key={`${fromDate}:${toDate}`} from={fromDate} to={toDate} />
        </Suspense>
      )}
      {workflow && (
        <Suspense fallback={null}>
          <WorkflowEventsPanel key={`${fromDate}:${toDate}`} from={fromDate} to={toDate} />
        </Suspense>
      )}

      {/* ⚠ The indentation inside this wrapper is DELIBERATELY not shifted: shifting is
          formatting of 160 lines, and that goes in a separate PR (CLAUDE.md, rule 4). */}
      {!other && (
      <>
      {/* ⚠ Filters in a SEPARATE row, not in the header: there are six, and in the header they
          would push the heading off the edge at laptop width. */}
      <FilterRow mb="xs" data-audit-filter-row="cells">
        {/* ✎ audit-filters-followup AC-10 (human 26.11, UI pass): "move this field here, it is logical" - "Document"
            FIRST in the cell filter row: "Row key" and "Column" depend on it. Only on the cell tab (on the others
            there is no document - a dead filter would read as "no changes for this document").
            audit-filters-live D2: the document is a CHOICE by name/code (as in "Documents"), the address holds the Id. Typed
            text only searches: "P1-V9-0001" no longer becomes document 190001. */}
        <Select
          size="xs"
          miw={220}
          searchable
          clearable
          label={t('audit.document')}
          // ⚠ `U-21`: the explanation stays for the screen reader, and the visible one is under the filter row (`FilterHints`).
          description={t('audit.documentHint')}
          styles={readerOnlyDescription}
          nothingFoundMessage={t('audit.filterNothing')}
          data={documentOptions}
          filter={keepPartOption}
          searchValue={documentSearch}
          onSearchChange={setDocumentSearch}
          value={documentId === null ? null : String(documentId)}
          onChange={(value, option) => {
            setPicked((previous) => ({ ...previous, document: value === null ? null : option }));
            setDocumentId(value === null ? null : Number(value));
          }}
        />
        {/* ⛔ `R-18`: the author is a CHOICE by name (`useAuthorOptions`), not by
            the `UserId` number, which a person does not know. */}
        <Select
          size="xs"
          miw={180}
          searchable
          clearable
          label={t('audit.author')}
          description={t('audit.authorHint')}
          styles={readerOnlyDescription}
          placeholder={t('audit.authorAny')}
          nothingFoundMessage={t('audit.filterNothing')}
          data={authorOptions}
          value={author === null ? null : String(author)}
          onChange={(value, option) => {
            setPicked((previous) => ({ ...previous, author: value === null ? null : option }));
            setAuthor(value === null ? null : Number(value));
          }}
        />
        <Select
          size="xs"
          miw={160}
          clearable
          label={t('audit.origin')}
          placeholder={t('audit.originAny')}
          // UI-38: origin in the mockup’s words ("Typed by a user", "Excel import"...), value is the server code.
          data={cellChangeOrigins.map((value) => ({ value, label: originLabel(value) }))}
          value={origin}
          onChange={(value) => {
            setOrigin(value);
          }}
        />
        <TextInput
          size="xs"
          miw={120}
          label={t('audit.rowKey')}
          description={t('audit.cellHint')}
          styles={readerOnlyDescription}
          value={rowKeyField.value}
          onFocus={rowKeyField.onFocus}
          onBlur={rowKeyField.onBlur}
          onChange={(event) => {
            rowKeyField.setValue(event.currentTarget.value);
            setRowKey(event.currentTarget.value);
          }}
        />
        {/* audit-filters-live D3: the column is a CHOICE by label (sheet / table / header) among the columns of the selected
            document in the log; "M10" only searches and no longer becomes column 10 with a false "No changes". */}
        <Select
          size="xs"
          miw={180}
          searchable
          clearable
          label={t('audit.columnDefId')}
          description={t('audit.cellHint')}
          styles={readerOnlyDescription}
          nothingFoundMessage={t('audit.filterNothing')}
          data={columnChoices}
          value={columnDefId === null ? null : String(columnDefId)}
          onChange={(value, option) => {
            setPicked((previous) => ({ ...previous, column: value === null ? null : option }));
            setColumnDefId(value === null ? null : Number(value));
          }}
        />
        <FilterInline>
          <Checkbox
            label={t('audit.lateOnly')}
            checked={lateOnly === 'true'}
            onChange={(event) => {
              setLateOnly(event.currentTarget.checked ? 'true' : null);
            }}
          />
        </FilterInline>
        {/* ⚠ The "single cell history" badge is not decoration: only in this state
            does the server accept the request under `Document.View` and with a 13-month window, and
            not under `Security.ViewAudit` and 92 days. Without a visible indicator a person does not
            understand why the same window is sometimes accepted and sometimes not. */}
        {single && (
          <FilterInline>
            <Badge size="sm" variant="light" color="brand">
              {t('audit.cell')}
            </Badge>
          </FilterInline>
        )}
      </FilterRow>

      {/* ⚠ `U-21`: the explanation is UNDER the row, not under the labels - otherwise the labels
          of fields with an explanation and without it stand at different heights. The explanation
          for "Document" is also here: the field lives in the header next to the dates, and its
          `description` shifted the header row in the same way. */}
      <FilterHints
        texts={[t('audit.documentHint'), t('audit.authorHint'), t('audit.cellHint')]}
        active={cellWithoutDocument ? t('audit.cellHint') : null}
      />

      {/* NF-8.9.6 / D-247: a window beyond the boundary of the "hot" log is read from the audit archive. Dates stay ordinary
          "From/To" fields: the button only sets them to 90 days before the archive boundary.
          ✎ AC-3 (C-10): NOT in the filter row and not a red "action" - this is not archiving (nothing is changed or deleted),
          but a jump to an old window; hence a separate row, the word "Show", with an explanation next to it and without a confirmation dialog. */}
      <Group gap="xs" mb="xs" data-audit-archive-row="">
        <Button
          variant="subtle"
          size="xs"
          data-audit-archive-window=""
          onClick={() => {
            const range = archiveWindow();
            setParams({ from: range.from, to: range.to });
          }}
        >
          {t('audit.archiveWindow')}
        </Button>
        <Text size="xs" c="dimmed">
          {t('audit.archiveWindowHint')}
        </Text>
      </Group>

      {/* Export is a server stream with the same filters and order; the cell address (single
          cell history under Document.View) has no export. */}
      {!single && (
        <AuditExportButton
          tab="cells"
          from={fromDate}
          to={toDate}
          fallbackName="audit-cells.csv"
          load={() => fetchCellsExport(applied)}
        />
      )}

      {/* F183L1: the project was moved between versions, and of some entries it is not certain to which column they belong. */}
      {shownChanges?.mayMissEntries && (
        <Text size="xs" c="dimmed" mb="xs" data-audit-may-miss="">
          {t('audit.mayMissEntries')}
        </Text>
      )}

      <AsyncBoundary<CellChangePage>
        isPending={changes.isPending && shownChanges === undefined}
        // ✎ W-3b: failure of the NEXT page does not hide the rows already shown - it is shown by the footer with "Retry".
        error={changes.isFetchNextPageError ? null : changes.error}
        data={shownChanges}
        isEmpty={(page) => page.items.length === 0}
        emptyTitle={t('audit.empty')}
        emptyHint={t('audit.emptyHint')}
        skeleton="table"
        onRetry={() => void changes.refetch()}
      >
        {(page) => (
          <>
            {/* ⛔ `memo` table (`R-18`), mockup form `UI-38` - see `CellChangesTable`. */}
            <CellChangesTable items={page.items} sort={sort} onSort={setSort} />

            {/* ⚠ Cursor pagination: a year's log is millions of rows, and
                `OFFSET` on page 200 would scan everything before it. */}
            {/* ✎ W-3b: pages are APPENDED. The footer is only over data of the CURRENT filter: under `useLastData` (the old
                filter is shown, the new result set is on its way) the cursor of the new result set does not exist yet. */}
            {changes.data !== undefined && (
              <InfiniteListFooter key={listKey} pager={changes} shown={page.items.length} total={page.totalCount} />
            )}
          </>
        )}
      </AsyncBoundary>
      </>
      )}
    </>
  );
}

/** Last received data - while new data is still on its way; a failure resets what was remembered. */
function useLastData<T>(data: T | undefined, healthy: boolean): T | undefined {
  const last = useRef<T | undefined>(undefined);

  if (!healthy) last.current = undefined;
  else if (data !== undefined) last.current = data;

  return data ?? last.current;
}

/**
 * Date in `YYYY-MM-DD` format N days before today.
 *
 * ⚠ Via local components, not `toISOString()`: that converts to UTC and
 * in the evening shifts the date a day back - the log for "today" would show
 * yesterday's.
 */
function isoDaysAgo(days: number): string {
  const date = new Date();
  date.setDate(date.getDate() - days);

  return todayDateOnly(date);
}
