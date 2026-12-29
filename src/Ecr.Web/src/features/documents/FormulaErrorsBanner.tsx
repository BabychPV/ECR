import { useMemo, useState, type JSX } from 'react';
import { Alert, Anchor, Button, Collapse, Group, Stack, Text } from '@mantine/core';
import type { DocumentTableDto } from '@/api/types';
import type { FormulaErrorIssue } from '@/features/calculationIssues/api';
import { copyFieldsOf } from '@/features/documents/sheetCopies/sheetCopyTypes';
import { usePeriodName, type PeriodName } from '@/features/documents/documentPeriod';
import { calcErrorCause, calcErrorSourceText, changedCellText, isApprovedNumber, isMark, isNotCalculated, isYearNumber } from '@/features/grid/calcError';
import { formatDateTime } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';

/** Prefix of the "banner collapsed" memory; key — `prefix:userId` (state is per user, as fg6). */
export const FormulaErrorsCollapsedKey = 'ecr.formulaErrors.collapsed';

function storageKeyOf(userId: number | undefined): string {
  return userId === undefined ? FormulaErrorsCollapsedKey : `${FormulaErrorsCollapsedKey}:${String(userId)}`;
}

/** ⛔ Without a saved choice the banner is EXPANDED: the error blocks submission, it is not hidden by default. */
function readCollapsed(key: string): boolean {
  try {
    return window.localStorage.getItem(key) === '1';
  } catch {
    return false;
  }
}

function writeCollapsed(key: string, collapsed: boolean): void {
  try {
    window.localStorage.setItem(key, collapsed ? '1' : '0');
  } catch {
    // Storage unavailable — the choice simply will not be remembered.
  }
}

/** Banner group: one table (original or copy) with its cells. */
interface FormulaErrorGroup {
  readonly key: string;
  readonly title: string;
  readonly tableInstanceId: number | null;
  readonly errors: readonly FormulaErrorIssue[];
}

/** Groups errors by table (code + copy); table and sheet names — from the document's table list. */
export function groupFormulaErrors(
  errors: readonly FormulaErrorIssue[],
  tables: readonly DocumentTableDto[],
): FormulaErrorGroup[] {
  const keyOf = (tableCode: string, copy: number | null): string =>
    copy === null ? tableCode : `${tableCode}#${String(copy)}`;
  const tableOf = new Map<string, DocumentTableDto>();
  for (const table of tables) tableOf.set(keyOf(table.tableCode, copyFieldsOf(table).sheetCopyId), table);

  const groups = new Map<string, FormulaErrorIssue[]>();
  for (const error of errors) {
    const key = keyOf(error.tableCode, error.sheetCopyId ?? null);
    const list = groups.get(key) ?? [];
    list.push(error);
    groups.set(key, list);
  }

  return [...groups.entries()].map(([key, list]) => {
    const table = tableOf.get(key);
    const tableName = table === undefined ? list[0]!.tableCode : localized(table.tableNameL10n) || list[0]!.tableCode;
    const sheetName = table === undefined ? '' : localized(table.sheetNameL10n) || table.sheetCode;
    return {
      key,
      title: sheetName.length > 0 ? `${sheetName} · ${tableName}` : tableName,
      tableInstanceId: table?.tableInstanceId ?? null,
      errors: list,
    };
  });
}

/** Error inputs as text "column=value; …" — as the banner shows them. */
function inputsText(error: FormulaErrorIssue): string {
  return (error.inputs ?? []).map((input) => `${input.columnCode}=${input.value ?? '∅'}`).join('; ');
}

/** Banner row: one error or several identical ones (same column, formula, code and inputs) in different rows. */
export interface FormulaErrorLine {
  readonly key: string;
  /** The first cell — "Go to cell" opens it. */
  readonly error: FormulaErrorIssue;
  /** All cells of the banner row in server (grid) order. */
  readonly cells: readonly FormulaErrorIssue[];
}

function rowTextOf(error: FormulaErrorIssue): string {
  return localized(error.rowLabelL10n ?? null) || String(error.rowNumber);
}

/**
 * ✎ B78 (live pass W15t, doc 96 Land): the same own error in several rows — ONE banner row with
 * a list of rows and a count. Cause of the repeats: different table rows with the same inputs (two rows with fuel 37,
 * two with 36) give the same reference-data error. These are different cells (the server returns each, the counter counts cells), but
 * for the person — one cause. Key: column + code + formula + inputs (`column=value`). "Not updated" is not merged:
 * the server already gives one record per source.
 */
export function mergeSameErrors(errors: readonly FormulaErrorIssue[]): FormulaErrorLine[] {
  const lines = new Map<string, FormulaErrorIssue[]>();
  for (const error of errors) {
    const key =
      error.kind === 'Error'
        ? ['E', error.columnCode, error.errorCode, error.formula ?? '', inputsText(error), error.miss?.registry ?? '', error.miss?.value ?? ''].join('\u0001')
        : [isNotCalculated(error) ? 'N' : isYearNumber(error) ? 'Y' : isApprovedNumber(error) ? 'A' : 'B', error.rowKey, error.columnCode, error.source?.tableCode, error.source?.rowKey, error.source?.columnCode]
            .map((part) => part ?? '')
            .join('\u0001');
    const list = lines.get(key) ?? [];
    list.push(error);
    lines.set(key, list);
  }

  return [...lines.entries()].map(([key, cells]) => {
    const first = cells[0]!;
    if (cells.length === 1) return { key, error: first, cells };

    const since = cells.map((c) => c.since).reduce((a, b) => (b < a ? b : a));
    const dependentCount = cells.reduce((sum, c) => sum + c.dependentCount, 0);
    return { key, error: { ...first, since, dependentCount }, cells };
  });
}

/** Description of one cell's error in words: cause (or source for "not updated"), formula, inputs, since when. */
function describe(error: FormulaErrorIssue, periodName: PeriodName): string {
  const parts: string[] = [];
  if (isNotCalculated(error)) {
    parts.push(t('document.formulaErrors.notCalculated'));
  } else if (isYearNumber(error)) {
    parts.push(t('document.formulaErrors.yearNumber'));
  } else if (isApprovedNumber(error)) {
    parts.push(
      error.source === null || error.source === undefined
        ? t('document.formulaErrors.approvedHidden')
        : t('document.formulaErrors.approvedBy', { source: changedCellText(error.source, periodName) }),
    );
  } else if (error.kind === 'Blocked') {
    parts.push(
      error.source === null || error.source === undefined
        ? t('document.formulaErrors.blockedHidden')
        : t('document.formulaErrors.blockedBy', { source: calcErrorSourceText(error.source) }),
    );
  } else {
    parts.push(calcErrorCause(error.errorCode, error.miss));
  }

  if (error.formula !== null && error.formula !== undefined) {
    parts.push(t('document.formulaErrors.formula', { formula: error.formula }));
  }

  if ((error.inputs ?? []).length > 0) {
    parts.push(t('document.formulaErrors.inputs', { inputs: inputsText(error) }));
  }

  parts.push(t('document.formulaErrors.since', { when: formatDateTime(error.since) }));

  // ✎ The root is shown once; dependents — only as a count (they are marked in the grid themselves).
  if (error.kind !== 'Blocked' && error.dependentCount > 0) {
    parts.push(t('document.formulaErrors.dependents', { count: String(error.dependentCount) }));
  }

  return parts.join(' · ');
}

/**
 * Cell label: the name of the template's fixed row, otherwise "row N"; for "not updated" — also the number of cells;
 * ✎ B78: the same error in several rows — "column, rows 1, 2 (cells: 2)".
 */
function cellLabel(line: FormulaErrorLine): string {
  const { error, cells } = line;
  const column = localized(error.columnHeaderL10n) || error.columnCode;
  if (cells.length > 1) {
    return t('document.formulaErrors.cellRows', {
      column,
      rows: cells.map(rowTextOf).join(', '),
      count: String(cells.length),
    });
  }

  const row = localized(error.rowLabelL10n ?? null);
  const cell =
    row.length > 0
      ? t('document.formulaErrors.cellNamed', { column, row })
      : t('document.formulaErrors.cell', { column, row: String(error.rowNumber) });

  return error.kind === 'Blocked' && error.dependentCount > 1
    ? t('document.formulaErrors.blockedCells', { cell, count: String(error.dependentCount) })
    : cell;
}

interface FormulaErrorsBannerProps {
  /** Session user: collapsing is remembered separately for each. */
  readonly userId?: number | undefined;
  readonly errors: readonly FormulaErrorIssue[];
  /** How many cells have an error in total (the server returns at most 500); without it — the list length. */
  readonly total?: number | undefined;
  /** All document tables for the period: table and sheet names, the instance to navigate to. */
  readonly tables: readonly DocumentTableDto[];
  /** Open a cell in the grid: sheet, scroll, focus (the same path as "rows without a rule"). */
  readonly onOpenCell: (tableInstanceId: number, rowKey: string, columnCode: string | null) => void;
  /** ✎ B78: the list inside "Technical details" of the calculation issues panel — without its own banner and collapsing. */
  readonly embedded?: boolean;
}

/**
 * ✎ C-1 (D-475): "Formula errors" above the grid — a group of the document calculation issues panel.
 *
 * ⛔ This is an ERROR that blocks submission (unlike "rows without a rule"): tone `statusError`, expanded by default.
 * Cell values are not changed — the grid shows the last correct one; the banner says which cell, what formula, why
 * (and with which inputs) and since when; the link opens the cell. ✎ One record per error ROOT with "N dependent
 * cells not updated" — the dependents are marked by the grid, the list does not show them one by one. Disappears by itself after a successful recalculation: the query
 * key lives under `['document', id, period]`, which a finished recalculation resets.
 */
export function FormulaErrorsBanner({
  userId,
  errors,
  total,
  tables,
  onOpenCell,
  embedded = false,
}: FormulaErrorsBannerProps): JSX.Element | null {
  const groups = useMemo(() => groupFormulaErrors(errors, tables), [errors, tables]);
  const periodName = usePeriodName();
  const storageKey = storageKeyOf(userId);
  const [collapsed, setCollapsed] = useState(() => readCollapsed(storageKey));

  if (groups.length === 0) return null;

  const toggle = (): void => {
    const next = !collapsed;
    setCollapsed(next);
    writeCollapsed(storageKey, next);
  };
  const bodyId = 'document-formula-errors-body';
  // Marks of approved numbers alone are a warning: not "formula errors", and nothing is blocked.
  const marksOnly = errors.every(isMark);
  const emptyOnly = errors.every(isNotCalculated);
  const title = emptyOnly
    ? t('document.formulaErrors.notCalculatedTitle')
    : marksOnly
      ? t('document.formulaErrors.approvedTitle')
      : t('document.formulaErrors.title');
  const count = String(Math.max(total ?? 0, errors.length));

  const list = (
    <Stack role="list" gap="xs" mt="xs" aria-label={title}>
      {groups.map((group) => (
        <div role="listitem" key={group.key} data-testid="document-formula-errors-group">
          <Text size="sm" fw={500}>
            {group.title}
          </Text>
          {mergeSameErrors(group.errors).map((line) => {
            const { error } = line;
            const cell = cellLabel(line);
            const tableInstanceId = group.tableInstanceId;
            return (
              <Text
                size="sm"
                key={line.key}
                data-testid="document-formula-error"
                data-kind={error.kind}
                data-cells={line.cells.length}
              >
                <Text span size="sm" fw={500}>
                  {cell}
                </Text>
                {': '}
                {describe(error, periodName)}
                {tableInstanceId !== null && (
                  <>
                    {' '}
                    <Anchor
                      component="button"
                      type="button"
                      size="sm"
                      aria-label={`${group.title} · ${cell} · ${t('document.formulaErrors.open')}`}
                      data-testid="document-formula-error-open"
                      onClick={() => onOpenCell(tableInstanceId, error.rowKey, error.columnCode)}
                    >
                      {t('document.formulaErrors.open')}
                    </Anchor>
                  </>
                )}
              </Text>
            );
          })}
        </div>
      ))}
    </Stack>
  );

  // ✎ B78: in the "Calculation issues" panel — only the list, in the collapsed "Technical details" (without its own banner).
  if (embedded) {
    return (
      <div data-testid="document-formula-errors">
        <Text size="sm" fw={600}>
          {title}
        </Text>
        {list}
      </div>
    );
  }

  return (
    <Alert color={marksOnly ? 'brand' : 'statusError'} variant="light" py="xs" data-testid="document-formula-errors">
      <Group justify="space-between" wrap="nowrap" gap="sm" align="center" preventGrowOverflow={false}>
        <Text size="sm" flex={1} miw={0}>
          <Text span size="sm" fw={600}>
            {title}
          </Text>
          {' · '}
          <Text span size="sm" role="status" data-testid="document-formula-errors-summary">
            {emptyOnly
              ? t('document.formulaErrors.notCalculatedSummary', { count })
              : marksOnly
                ? t('document.formulaErrors.approvedSummary', { count })
                : t('document.formulaErrors.summary', { count })}
          </Text>
        </Text>
        <Button
          variant="subtle"
          size="xs"
          aria-expanded={!collapsed}
          aria-controls={bodyId}
          onClick={toggle}
          style={{ flexShrink: 0 }}
        >
          {collapsed ? t('calculationIssues.show') : t('calculationIssues.hide')}
        </Button>
      </Group>

      <Collapse in={!collapsed} id={bodyId}>
        {list}
      </Collapse>
    </Alert>
  );
}
