import { useState, type JSX } from 'react';
import { Badge, Box, Button, Checkbox, Group, Text } from '@mantine/core';
import { auditValueText, rowText } from '@/features/audit/auditValue';
import { originLabel } from '@/features/audit/CellChangesTable';
import { usePeriodName } from '@/features/documents/documentPeriod';
import { useSheetActivity, type SheetActivityItem } from '@/features/workflow/sheetActivityApi';
import { approvalReasonText } from '@/features/workflow/outOfDate';
import { countsSourceValues, sourceRefreshText } from '@/features/workflow/sourceRefresh';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { keptRead } from '@/shared/ui/keptRead';
import { Timestamp } from '@/shared/ui/Timestamp';
import { isOpaqueRowKey } from '@/features/grid/rowKeyText';
import { addressChip } from './inspectorModel';

/** /** The sheet whose log the panel shows. */
export interface InspectorSheet {
  readonly sheetDefId: number;
  readonly code: string;
  readonly name: string;
}

/** /** The cell address from a log row - for jumping into the grid. */
export interface SheetLogTarget {
  readonly sheetCode: string;
  readonly tableCode: string;
  readonly rowKey: string;
  readonly columnCode: string;
  /** Month of the edit. */
  readonly periodKey?: number;
}

/** /** How many characters of a process comment are shown in the row (the full text is in `title`). */
export const SheetLogReasonMax = 300;

export interface SheetLogProps {
  readonly documentId: number;
  readonly periodKey: number;
  readonly sheet: InspectorSheet | null;
  /** Clicking an edit row leads to the cell; `undefined` - rows are not clickable. */
  readonly onOpenCell?: ((target: SheetLogTarget) => void) | undefined;
  /**
   * ✎ LAND-YEAR L7b (plan item 6): a "year" document (`YearWithMonthColumns`) — the log of ALL months of the year, merged by the server
   * by time (`?year=true`), and each row names its month: an edit of September in the "year" log without a month name
   * would read as an edit of the anchor. A per-month copy is the log of one period, as before, without a label.
   */
  readonly year?: boolean;
}

/**
 * Sheet action log (History tab without a selected cell / "Sheet log" mode): one line per action, newest
 * first, without grouping. Value edits by people (grid, import, approver edit) and process actions with a comment.
 *
 * ⛔ What a person sees is decided by the SERVER (permission, sheet and table read bounds, period): the client filters nothing and does not
 * guess. System changes (recalculation, integration) - only behind a flag; import is a human action. The comment and value
 * are rendered as text (React escapes), a long comment is truncated.
 *
 * Adding and deleting rows (`kind: RowChange`, `action: RowAdded | RowDeleted`) the server records in `aud.RowChange`
 * only for tables the reader sees; the client only shows them (table · row key), without cell values.
 */
export function SheetLog({ documentId, periodKey, sheet, onOpenCell, year = false }: SheetLogProps): JSX.Element {
  const [includeSystem, setIncludeSystem] = useState(false);
  const log = useSheetActivity(documentId, sheet?.sheetDefId ?? 0, periodKey, includeSystem, sheet !== null, year);

  if (sheet === null) {
    return <Empty title={t('inspector.sheetHistoryTitle')} hint={t('inspector.sheetHistoryEmpty')} />;
  }

  const { lost, notice } = keptRead(log);
  const items = log.data?.pages.flatMap((page) => (Array.isArray(page.items) ? page.items : [])) ?? [];

  return (
    <div data-inspector-sheet-history="">
      <Box px="sm" py="xs">
        <Checkbox
          size="xs"
          checked={includeSystem}
          onChange={(event) => setIncludeSystem(event.currentTarget.checked)}
          label={t('inspector.history.includeSystem')}
          data-inspector-include-system=""
        />
      </Box>

      {(lost ?? notice) !== null && <Box p="sm">{lost ?? notice}</Box>}

      {lost === null && log.data === undefined && (
        <Text size="sm" c="dimmed" p="sm" role="status">
          {t('inspector.loading')}
        </Text>
      )}

      {lost === null && log.data !== undefined && items.length === 0 && (
        <Empty title={t('inspector.sheetHistoryTitle')} hint={t('inspector.sheetHistoryEmpty')} />
      )}

      {/* F183L1: the project was moved between versions, and of some entries it is not certain to which column they belong. */}
      {log.data?.pages[0]?.mayMissEntries && (
        <Text size="xs" c="dimmed" px="sm" pb="xs" data-inspector-may-miss="">
          {t('inspector.sheetHistoryMayMiss')}
        </Text>
      )}

      {lost === null && items.length > 0 && (
        <div role="list" aria-label={t('inspector.sheetHistoryTitle')}>
          {items.map((item, index) => (
            // A row has no id of its own: the list is only read and read further from the end - position is an honest key.
            <SheetLogRow key={index} item={item} sheetCode={sheet.code} onOpenCell={onOpenCell} year={year} />
          ))}
        </div>
      )}

      {log.hasNextPage && (
        <Box p="sm">
          <Button
            size="xs"
            variant="subtle"
            loading={log.isFetchingNextPage}
            onClick={() => void log.fetchNextPage()}
            data-inspector-load-more=""
          >
            {t('inspector.history.loadMore')}
          </Button>
        </Box>
      )}
    </div>
  );
}

/** One line of the log; also the list of changes since the submission in the approval dialog. */
export function SheetLogRow({
  item,
  sheetCode,
  onOpenCell,
  year,
}: {
  item: SheetActivityItem;
  sheetCode: string;
  onOpenCell?: ((target: SheetLogTarget) => void) | undefined;
  year: boolean;
}): JSX.Element {
  const month = year ? <MonthTag periodKey={item.periodKey} /> : null;
  if (item.kind === 'CellEdit') {
    return <CellEditRow item={item} sheetCode={sheetCode} onOpenCell={onOpenCell} month={month} />;
  }

  return item.kind === 'RowChange' ? <RowChangeRow item={item} month={month} /> : <WorkflowRow item={item} month={month} />;
}

/** /** ✎ LAND-YEAR L7b: the month of a year-log row ("September 2026") — by name, as in the table chat. */
function MonthTag({ periodKey }: { periodKey: number }): JSX.Element {
  const periodName = usePeriodName();

  return (
    <Text size="xs" c="dimmed" data-inspector-log-period={periodKey}>
      {periodName(periodKey)}
    </Text>
  );
}

/** Why the results are out of date: the entry has no row, its origin says what happened. */
function outOfDateHint(origin: string | null | undefined): string {
  switch (origin) {
    case 'FormulasNotWorkedOut':
      return t('inspector.resultsOutOfDateFormulasHint');
    case 'SheetReturned':
      return t('inspector.resultsOutOfDateReturnedHint');
    case 'MethodologyPublished':
      return t('inspector.resultsOutOfDateMethodologyHint');
    case 'CalculationSettings':
      return t('inspector.resultsOutOfDateSettingsHint');
    case 'HeaderChanged':
      return t('inspector.resultsOutOfDateHeaderHint');
    case 'SheetNameChanged':
      return t('inspector.resultsOutOfDateSheetNameHint');
    case 'ReadByOtherMonth':
      return t('inspector.resultsOutOfDateOtherMonthHint');
    case 'RegistryChanged':
      return t('inspector.resultsOutOfDateRegistryHint');
    case 'VersionMigration':
    default:
      return t('inspector.resultsOutOfDateHint');
  }
}

/** /** Row added / deleted: action, time, performer, table · row key, origin. */
function RowChangeRow({ item, month }: { item: SheetActivityItem; month: JSX.Element | null }): JSX.Element {
  // An entry without a row: the version of the whole sheet changed. It says what happened and what to do, not a table and a row.
  const outOfDate = item.action === 'ResultsOutOfDate';
  const row = [
    localized(item.tableNameL10n) || (item.tableCode ?? ''),
    // ✎ ux-tester-b48-meds AC-2: a row - by name or "Row N", not by a hex key.
    rowText({
      rowKey: item.rowKey ?? '',
      rowLabelL10n: item.rowLabelL10n ?? null,
      rowOrdinal: item.rowOrdinal ?? null,
      // ✎ fx-b48-meds AC-2: a row-log record without a row number on screen (row deleted, old record) — the service key is not shown.
      rowAddedByUser: item.rowAddedByUser ?? isOpaqueRowKey(item.rowKey ?? ''),
    }),
  ]
    .filter((part) => part.length > 0)
    .join(' · ');
  const where = outOfDate ? outOfDateHint(item.origin) : row;

  return (
    <div role="listitem" className="ecr-insp-hist" data-inspector-sheet-event={item.action ?? 'RowChange'}>
      <Group justify="space-between" gap="xs" wrap="nowrap">
        <Text size="sm" fw={500}>
          {rowActionLabel(item.action ?? '')}
        </Text>
        <Text size="xs" c="dimmed">
          <Timestamp value={item.at} />
        </Text>
      </Group>
      {month}
      <Text size="xs" c="dimmed" data-inspector-author="">
        {actorOf(item)}
      </Text>
      <Text size="xs" c="dimmed" style={{ overflowWrap: 'anywhere' }} data-inspector-row-where="">
        {where}
      </Text>
      <Group gap="xs">
        <Badge size="xs" variant="default" radius="sm" tt="none">
          {`${t('audit.origin')}: ${originLabel(item.origin ?? '')}`}
        </Badge>
      </Group>
    </div>
  );
}

/**
 * Literal keys for the catalog guard. The existing texts "Row added" / "Row deleted" (ru/kz in the catalog) are the same
 * words as here; "Row restored" has its own key. An unknown action — the raw code.
 */
function rowActionLabel(action: string): string {
  switch (action) {
    case 'RowAdded':
      return t('permits.page.row.added');
    case 'RowDeleted':
      return t('permits.page.row.deleted');
    case 'RowRestored':
      return t('inspector.rowRestored');
    case 'ResultsOutOfDate':
      return t('documents.calculationResultsStale');
    default:
      return action;
  }
}

/** /** Performer name: for a person - the name, for the system - a localized label. */
function actorOf(item: SheetActivityItem): string {
  return item.byDisplayName === 'system' ? t('audit.systemAuthor') : item.byDisplayName;
}

function CellEditRow({
  item,
  sheetCode,
  onOpenCell,
  month,
}: {
  item: SheetActivityItem;
  sheetCode: string;
  onOpenCell: ((target: SheetLogTarget) => void) | undefined;
  month: JSX.Element | null;
}): JSX.Element {
  const rowKey = item.rowKey ?? '';
  const columnCode = item.columnCode ?? '';
  const tableCode = item.tableCode ?? '';
  const where = [
    localized(item.tableNameL10n),
    // ✎ DOCUX (UI review 27.11): a row without a label — "Row N" (like a formula row), not the key "p1-T3_00-0020".
    rowText({
      rowKey,
      rowLabelL10n: item.rowLabelL10n ?? null,
      rowOrdinal: item.rowOrdinal ?? null,
      rowAddedByUser: item.rowAddedByUser ?? null,
    }),
    localized(item.columnHeaderL10n) || columnCode,
  ]
    .filter((part) => part.length > 0)
    .join(' · ');
  const canOpen = onOpenCell !== undefined && rowKey.length > 0 && columnCode.length > 0 && tableCode.length > 0;

  const body = (
    <>
      <Group justify="space-between" gap="xs" wrap="nowrap">
        <Text size="sm" fw={500} data-inspector-author="">
          {actorOf(item)}
        </Text>
        <Text size="xs" c="dimmed">
          <Timestamp value={item.at} />
        </Text>
      </Group>
      {month}
      <Text size="xs" c="dimmed" style={{ overflowWrap: 'anywhere' }} data-inspector-cell-where="">
        {where}
      </Text>
      <div className="ecr-insp-diff">
        {/* ✎ fx-doc-workflow-ux AC-5 (A-27): labels "Было" / "Стало" (Was / Became) — without them two values read as "12 15" or "15 12". */}
        <span className="ecr-insp-diff-label">{t('inspector.diffWas')}</span>
        {item.oldValue === null ? (
          <Text span c="dimmed">—</Text>
        ) : (
          <s title={item.oldValue} data-inspector-old="">
            {auditValueText(item.oldValue, item.columnDataType, item.columnScale, item.oldValueLabelL10n)}
          </s>
        )}
        <svg width={14} height={14} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.75} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true" focusable="false">
          <path d="M5 12h14M13 6l6 6-6 6" />
        </svg>
        <span className="ecr-insp-diff-label">{t('inspector.diffNow')}</span>
        {/* ⛔ The value — by the column display rule (`auditValueText`, like the Audit tab and the grid), not in the storage format
            (`437.6311000000000000`); the exact value stays in `title`. Non-numeric columns — unchanged. */}
        <span title={item.newValue ?? undefined} data-inspector-new="">
          {item.newValue === null ? '—' : auditValueText(item.newValue, item.columnDataType, item.columnScale, item.newValueLabelL10n)}
        </span>
      </div>
      <Group gap="xs">
        <Badge size="xs" variant="default" radius="sm" tt="none">
          {`${t('audit.origin')}: ${originLabel(item.origin ?? '')}`}
        </Badge>
        {(item.source ?? '') !== '' && (
          <Badge size="xs" variant="default" radius="sm" tt="none" data-inspector-source="">
            {`${t('audit.source')}: ${item.source ?? ''}`}
          </Badge>
        )}
      </Group>
    </>
  );

  if (!canOpen) {
    return (
      <div role="listitem" className="ecr-insp-hist" data-inspector-sheet-event="CellEdit">
        {body}
      </div>
    );
  }

  return (
    <div role="listitem" data-inspector-sheet-event="CellEdit">
      <button
        type="button"
        className="ecr-insp-hist ecr-insp-hist-open"
        title={`${t('document.validationGoTo')}: ${addressChip(rowKey, columnCode)}`}
        onClick={() => onOpenCell({ sheetCode, tableCode, rowKey, columnCode, ...(month === null ? {} : { periodKey: item.periodKey }) })}
      >
        {body}
      </button>
    </div>
  );
}

function WorkflowRow({ item, month }: { item: SheetActivityItem; month: JSX.Element | null }): JSX.Element {
  const periodName = usePeriodName();
  const reason = countsSourceValues(item.action) ? sourceRefreshText(item.reason) : approvalReasonText(item.reason, periodName);
  const clipped = reason.length > SheetLogReasonMax ? `${reason.slice(0, SheetLogReasonMax)}…` : reason;

  return (
    <div role="listitem" className="ecr-insp-hist" data-inspector-sheet-event={item.action ?? 'Workflow'}>
      <Group justify="space-between" gap="xs" wrap="nowrap">
        <Text size="sm" fw={500}>
          {eventActionLabel(item.action ?? '')}
        </Text>
        <Text size="xs" c="dimmed">
          <Timestamp value={item.at} />
        </Text>
      </Group>
      {month}
      <Text size="xs" c="dimmed">
        {actorOf(item)}
      </Text>
      {clipped.length > 0 && (
        <Text size="sm" title={reason} style={{ whiteSpace: 'pre-line', overflowWrap: 'anywhere' }} data-inspector-sheet-reason="">
          {clipped}
        </Text>
      )}
    </div>
  );
}

/** /** Literal keys (not composed strings): the catalog guard sees every key. An unknown action - the raw code. */
function eventActionLabel(action: string): string {
  switch (action) {
    case 'Submit':
      return t('workflow.eventAction.Submit');
    case 'Approve':
      return t('workflow.eventAction.Approve');
    case 'ApproveStep':
      return t('workflow.eventAction.ApproveStep');
    case 'Reject':
      return t('workflow.eventAction.Reject');
    case 'Reopen':
      return t('workflow.eventAction.Reopen');
    case 'Recall':
      return t('workflow.eventAction.Recall');
    case 'SourceRefreshed':
      return t('workflow.eventAction.SourceRefreshed');
    case 'WaitingValuesDecided':
      return t('workflow.eventAction.WaitingValuesDecided');
    default:
      return action;
  }
}

function Empty({ title, hint }: { title: string; hint: string }): JSX.Element {
  return (
    <div className="ecr-insp-empty">
      <b>{title}</b>
      <span>{hint}</span>
    </div>
  );
}
