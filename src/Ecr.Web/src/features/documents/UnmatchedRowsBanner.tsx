import { Fragment, useMemo, useState, type JSX } from 'react';
import { Alert, Anchor, Button, Collapse, Group, Stack, Text } from '@mantine/core';
import type { DocumentTableDto } from '@/api/types';
import { formatDateTime } from '@/shared/format/datetime';
import { language, t } from '@/shared/i18n';
import type { UnmatchedRows } from './useUnmatchedRows';
import { StepTraceModal, type StepTraceTarget } from './StepTraceModal';
import { listPartText } from '@/shared/ui/listPart';
import {
  groupRowCount,
  groupUnmatchedRows,
  unmatchedRowCount,
  type UnmatchedRowRef,
  type UnmatchedTableHint,
} from './unmatchedRowsModel';

/** Prefix of the «banner collapsed» memory; the key is `prefix:userId` (human rule fg6: the state is per user). */
export const UnmatchedCollapsedKey = 'ecr.unmatchedRows.collapsed';

/** Collapse-memory key for a user; without a known user — the shared prefix. */
export function unmatchedCollapsedKey(userId: number | undefined): string {
  return userId === undefined ? UnmatchedCollapsedKey : `${UnmatchedCollapsedKey}:${String(userId)}`;
}

/** How many allowed values are shown in the table hint; the rest — «+N» with the list in a tooltip. */
export const AllowedValuesShown = 8;

/** How many table groups are visible in the expanded banner (~160 px); the rest — behind «Show all N tables» (fg6 F13). */
export const GroupsShown = 3;

/** How many row links are shown in a table group; the rest — «and N more». */
export const RowLinksPerTable = 20;

/**
 * ✎ fg6 F13 (human: «must not take the whole window and must be collapsible»): without a saved choice the banner is
 * COLLAPSED — only the summary row; it stays expanded only after an explicit «Show rows» (`0` in the storage).
 */
function readCollapsed(key: string): boolean {
  try {
    return window.localStorage.getItem(key) !== '0';
  } catch {
    return true;
  }
}

function writeCollapsed(key: string, collapsed: boolean): void {
  try {
    window.localStorage.setItem(key, collapsed ? '1' : '0');
  } catch {
    // Storage is unavailable — the choice simply will not be remembered.
  }
}

interface UnmatchedRowsBannerProps {
  /** Session user: collapsing is remembered separately for each (fg6). */
  readonly userId?: number | undefined;
  readonly rows: UnmatchedRows;
  /** All tables of the document for the period: table and sheet names, the instance to navigate to. */
  readonly tables: readonly DocumentTableDto[];
  /**
   * Open a row in the grid: sheet, scroll, focus and highlight (the remarks path, `FR-5.6`). ✎ 10.11: for a rejected
   * row — straight to the column that must be filled (`columnCode`); `null` — the first column.
   */
  readonly onOpenRow: (tableInstanceId: number, rowKey: string, columnCode: string | null) => void;
  /** Narrow screen (document is read-only): the hint action — open the document wider, not F9 (UAT 08.11). */
  readonly narrow?: boolean;
  /** ✎ B78: content inside the «Technical details» of the calculation issues panel — without its own banner and collapsing. */
  readonly embedded?: boolean;
  /**
   * ✎ D-565: document and period — so that a StepError row, for which the run recorded steps, opens the step that failed
   * (`GET …/calculation-steps`). Without them there is no button (only the jump to the row, as before).
   */
  readonly documentId?: number | undefined;
  readonly periodKey?: number | undefined;
}

/** ✎ D-565: period of the row's run — for the yearly layout the row's month, otherwise the page period. */
function rowPeriodKey(periodKey: number, monthNumber: number | null): number {
  return monthNumber === null ? periodKey : Math.floor(periodKey / 100) * 100 + monthNumber;
}

/**
 * «Some rows were not included in the calculation» above the grid (D14 + AN-69; UAT 08.11 b1–b4).
 *
 * ⛔ This is INFORMATION, not an error: the mockup's `info` tone (`Alert color="brand" variant="light"`); the hint says why the rows
 * are not calculated and what to do IF a row has to be calculated (fresh look 08.11: without «nothing to fix» next to the action). Rows filtered out by the status «not Running» (D-425), as
 * «without a rule», do not get here; ✎ B66 — only ONE summary per table (`RowInactive`, a count without links), and methodology
 * step errors — as a `StepError` group (row · step · code).
 *
 * ⚠ Groups — a table with a sheet and a count («Utility · 9.01 Unit 400 — rows: 2»), each row is a link button
 * that opens it in the grid. Collapsing is remembered (`localStorage` under `try/catch`), the count is visible even when collapsed.
 *
 * ⚠ The previous collapsible AN-69 panel (`CalculationIssuesPanel`, yellow, active sheet only) showed THE SAME rows
 * a second time in another tone — it was replaced by this banner; the marks in the table tree stayed.
 */
export function UnmatchedRowsBanner({
  userId,
  rows,
  tables,
  onOpenRow,
  narrow = false,
  embedded = false,
  documentId,
  periodKey,
}: UnmatchedRowsBannerProps): JSX.Element | null {
  const groups = useMemo(
    () => groupUnmatchedRows(rows.issues, tables, rows.hints),
    [rows.issues, tables, rows.hints],
  );
  const storageKey = unmatchedCollapsedKey(userId);
  const [collapsed, setCollapsed] = useState(() => readCollapsed(storageKey));
  const [allGroups, setAllGroups] = useState(false);
  const [stepTarget, setStepTarget] = useState<StepTraceTarget | null>(null);

  if (groups.length === 0) return null;

  const count = unmatchedRowCount(groups);
  const toggle = (): void => {
    const next = !collapsed;
    setCollapsed(next);
    writeCollapsed(storageKey, next);
  };
  const bodyId = 'document-unmatched-rows-body';

  const body = (
    <>
      {groups.some((group) => !group.rejected && !group.stepError && !group.inactive && group.held.length === 0) && (
        <Text size="sm" mt="xs" data-testid="document-unmatched-rows-hint">
          {t(narrow ? 'document.unmatchedRows.hintNarrow' : 'document.unmatchedRows.hint')}
        </Text>
      )}
      {groups.some((group) => group.rejected && !group.missingInputs) && (
        <Text size="sm" mt="xs" data-testid="document-rejected-rows-hint">
          {t('document.rejectedRows.hint')}
        </Text>
      )}
      {groups.some((group) => group.missingInputs) && (
        <Text size="sm" mt="xs" data-testid="document-missing-input-rows-hint">
          {t('document.missingInputRows.hint')}
        </Text>
      )}
      {groups.some((group) => group.stepError) && (
        <Text size="sm" mt="xs" data-testid="document-step-error-rows-hint">
          {t('document.stepErrorRows.hint')}
        </Text>
      )}
      {groups.some((group) => group.inactive) && (
        <Text size="sm" mt="xs" data-testid="document-inactive-rows-hint">
          {t('document.inactiveRows.hint')}
        </Text>
      )}
      <Stack
        role="list"
        gap="xs"
        mt="xs"
        aria-label={t('calculationIssues.listLabel')}
      >
        {(allGroups ? groups : groups.slice(0, GroupsShown)).map((group) => {
          const shown = group.rows.slice(0, RowLinksPerTable);
          const more = group.rows.length - shown.length;
          const table = group.sheetName.length > 0 ? `${group.sheetName} · ${group.tableName}` : group.tableName;

          return (
            <div role="listitem" key={group.key} data-testid="document-unmatched-rows-group">
              <Text size="sm" span fw={500}>
                {group.held.length > 0
                  ? `${table} · ${t(group.missingYear ? 'inspector.issues.calc.yearMissing.problem' : 'inspector.issues.calc.yearHeld.problem', { columns: group.held.map((column) => column.name).join(', ') })}`
                  : groupTitle(group.inactive, group.stepError, group.missingInputs, group.rejected, table, groupRowCount(group))}
              </Text>
              {group.hint === null && group.methodologyCode !== null && (
                <Text size="xs" span>
                  {` · ${group.methodologyCode}`}
                </Text>
              )}
              {group.hint !== null && <AllowedValues hint={group.hint} />}
              {/* ✎ D-565: there are no steps for this run — say why and who can enable tracing (with a jump). */}
              {group.stepError && group.traceOff.length > 0 && (
                <Text size="sm" data-testid="document-step-error-trace-off">
                  {t('document.stepErrorRows.traceOff', {
                    methodologies: group.traceOff.map((m) => m.code ?? String(m.methodologyId)).join(', '),
                  })}{' '}
                  {group.traceOff.map((m, index) => (
                    <Fragment key={m.methodologyId}>
                      {index > 0 && ' · '}
                      <Anchor
                        href={`/admin/methodologies/${String(m.methodologyId)}/versions`}
                        size="sm"
                        data-testid="document-step-error-trace-link"
                      >
                        {t('document.stepErrorRows.traceOffLink', { methodology: m.code ?? String(m.methodologyId) })}
                      </Anchor>
                    </Fragment>
                  ))}
                </Text>
              )}
              {/* B66: summary of inactive — only a count, without per-row links (exclusion by design). */}
              {!group.inactive && (
                <Group gap="xs" wrap="wrap">
                  {shown.map((row, index) => {
                    const label = rowLabel(row, group.rejected);
                    const tableInstanceId = group.tableInstanceId;
                    // ✎ Fresh look 08.11: links are separated by a visible « · », otherwise «Row 2: «Coal» Row 3: «Oil»» reads as one phrase.
                    const separator =
                      index > 0 ? (
                        <Text span size="sm" aria-hidden="true">
                          ·
                        </Text>
                      ) : null;

                    return tableInstanceId === null ? (
                      <Fragment key={row.rowKey}>
                        {separator}
                        <Text size="sm" span>
                          {label}
                        </Text>
                      </Fragment>
                    ) : (
                      <Fragment key={row.rowKey}>
                      {separator}
                      <Anchor
                        component="button"
                        type="button"
                        size="sm"
                        data-testid={
                          group.stepError
                            ? 'document-step-error-row-link'
                            : group.rejected
                              ? 'document-rejected-row-link'
                              : 'document-unmatched-row-link'
                        }
                        data-row-key={row.rowKey}
                        aria-label={`${table} · ${label}`}
                        onClick={() =>
                          onOpenRow(tableInstanceId, row.rowKey, row.missingColumns.find((c) => c.column)?.code ?? null)
                        }
                      >
                        {label}
                      </Anchor>
                      {/* ✎ D-565: the run recorded steps — open the step that failed and its inputs. */}
                      {row.stepError?.trace === 'Recorded' && documentId !== undefined && periodKey !== undefined && (
                        <Anchor
                          component="button"
                          type="button"
                          size="xs"
                          data-testid="document-step-error-show-step"
                          data-row-key={row.rowKey}
                          aria-label={`${table} · ${label} · ${t('document.stepErrorRows.showStep')}`}
                          onClick={() =>
                            setStepTarget({
                              documentId,
                              periodKey: rowPeriodKey(periodKey, row.stepError?.monthNumber ?? null),
                              tableInstanceId,
                              rowKey: row.rowKey,
                              label,
                              stepCode: row.stepError?.step ?? null,
                              methodologyId: row.stepError?.methodologyId ?? null,
                            })
                          }
                        >
                          ({t('document.stepErrorRows.showStep')})
                        </Anchor>
                      )}
                      </Fragment>
                    );
                  })}
                  {more > 0 && (
                    <Text size="sm" span>
                      {t('document.unmatchedRows.more', { count: String(more) })}
                    </Text>
                  )}
                </Group>
              )}
            </div>
          );
        })}
      </Stack>
      {!allGroups && groups.length > GroupsShown && (
        <Button
          variant="subtle"
          size="xs"
          mt="xs"
          onClick={() => setAllGroups(true)}
          data-testid="document-unmatched-rows-all-tables"
        >
          {t('document.unmatchedRows.showAllTables', { count: String(groups.length) })}
        </Button>
      )}
      {/* ⚠ Only when open: the steps query (and the query provider) are needed only after a click. */}
      {stepTarget !== null && <StepTraceModal target={stepTarget} onClose={() => setStepTarget(null)} />}
    </>
  );

  // ✎ B78: in the «Calculation issues» panel — only the content, inside the collapsed «Technical details» (without its own banner).
  if (embedded) {
    return (
      <div data-testid="document-unmatched-rows">
        <Text size="sm" fw={600} data-testid="document-unmatched-rows-title">
          {t('document.unmatchedRows.title')}
        </Text>
        {body}
      </div>
    );
  }

  return (
    // ✎ fg6 (human 08.11): the informational banner is compact - one summary row (name · count · time), the hint
    // ≤ 2 rows at 1335 px, then the list; collapsed - only the summary row.
    <Alert color="brand" variant="light" py="xs" data-testid="document-unmatched-rows">
      {/* ⛔ Human check 08.11 (b4 at 375 px): Group `preventGrowOverflow` by default divides the width between
          the children, and the button was squeezed to «Shov». Now the summary wraps (flex 1, miw 0), and the button does not shrink. */}
      <Group justify="space-between" wrap="nowrap" gap="sm" align="center" preventGrowOverflow={false}>
        <Text size="sm" flex={1} miw={0}>
          <Text span size="sm" fw={600} data-testid="document-unmatched-rows-title">
            {t('document.unmatchedRows.title')}
          </Text>
          {' · '}
          {/* ⚠ `role="status"` — on the text with the count: Mantine `Alert` does not accept its own `role` (always `alert`). */}
          <Text span size="sm" role="status" data-testid="document-unmatched-rows-summary">
            {t('document.unmatchedRows.summary', {
              rows: plural('document.unmatchedRows.rows', count),
              tables: plural('document.unmatchedRows.tables', groups.length),
            })}
            {rows.finishedAt !== null && ` · ${t('document.unmatchedRows.lastRun', { time: formatDateTime(rows.finishedAt) })}`}
          </Text>
        </Text>
        <Button
          variant="subtle"
          size="xs"
          aria-expanded={!collapsed}
          aria-controls={bodyId}
          onClick={toggle}
          data-testid="document-unmatched-rows-toggle"
          style={{ flexShrink: 0 }}
        >
          {collapsed ? t('calculationIssues.show') : t('calculationIssues.hide')}
        </Button>
      </Group>

      <Collapse in={!collapsed} id={bodyId}>
        {body}
      </Collapse>
    </Alert>
  );
}

/**
 * Count in words in the interface language: keys `<key>.one|few|other` (`Intl.PluralRules`; `many` is read as `other`).
 * ⚠ The internal code `kz` is `kk` for Intl (Kazakh distinguishes only one/other; in the kz catalog the forms are identical).
 */
export function plural(key: 'document.unmatchedRows.rows' | 'document.unmatchedRows.tables', count: number): string {
  let category: string;
  try {
    category = new Intl.PluralRules(language() === 'kz' ? 'kk' : language()).select(count);
  } catch {
    category = count === 1 ? 'one' : 'other';
  }
  const params = { count: String(count) };

  // ⛔ Keys as literals: the `EndpointCoverageTests` guard does not accept a catalog key built from variables.
  if (key === 'document.unmatchedRows.rows') {
    if (category === 'one') return t('document.unmatchedRows.rows.one', params);
    if (category === 'few') return t('document.unmatchedRows.rows.few', params);

    return t('document.unmatchedRows.rows.other', params);
  }
  if (category === 'one') return t('document.unmatchedRows.tables.one', params);
  if (category === 'few') return t('document.unmatchedRows.tables.few', params);

  return t('document.unmatchedRows.tables.other', params);
}

/** Group title by kind: inactive (B66), step error (B66), without inputs, rejected, without a rule. */
function groupTitle(
  inactive: boolean,
  stepError: boolean,
  missingInputs: boolean,
  rejected: boolean,
  table: string,
  count: number,
): string {
  const rows = plural('document.unmatchedRows.rows', count);
  if (inactive) return t('document.inactiveRows.group', { table, rows });
  if (stepError) return t('document.stepErrorRows.group', { table, rows });
  if (missingInputs) return t('document.missingInputRows.group', { table, rows });
  if (rejected) return t('document.rejectedRows.group', { table, rows });

  return t('document.unmatchedRows.group', { table, rows });
}

/**
 * Row label: number and (with a hint) the current value in the rule columns — «Row 2: «Sample A-0»».
 * ✎ 10.11: rejected by the category rule — the rule and the columns to fill: «Row 1 · rule R_C05_01_01: fill …».
 */
function rowLabel(row: UnmatchedRowRef, rejected: boolean): string {
  // B66: step error — «Row 4 · step «Total»: #VALUE» (+ how many more row steps failed).
  if (row.stepError !== null) {
    const params = { row: String(row.rowNumber), step: row.stepError.step, error: row.stepError.error };
    return row.stepError.failedSteps > 1
      ? t('document.stepErrorRows.rowMore', { ...params, more: String(row.stepError.failedSteps - 1) })
      : t('document.stepErrorRows.row', params);
  }
  if (rejected) {
    const rule = row.ruleCode ?? t('document.rejectedRows.ruleUnknown');
    if (row.missingColumns.length === 0) return t('document.rejectedRows.row', { row: String(row.rowNumber), rule });

    return t('document.rejectedRows.rowFill', {
      row: String(row.rowNumber),
      rule,
      // AN-164b: an input outside the table columns is already labelled by the catalog («input data «code»») — without the second quotes.
      columns: row.missingColumns.map((column) => (column.column ? `«${column.name}»` : column.name)).join(', '),
    });
  }
  if (row.currentValues === null) return t('document.unmatchedRows.row', { row: String(row.rowNumber) });

  const value = row.currentValues.map((v) => (v === '' ? t('document.unmatchedRows.emptyValue') : v)).join(' / ');

  return t('document.unmatchedRows.rowValue', { row: String(row.rowNumber), value });
}

/**
 * «Calculated only for <column>: 0903, 0905, … +N» — allowed values of the table rules (UAT 08.11 b3).
 *
 * ⚠ The rest beyond `AllowedValuesShown` — behind the «+N more» button that expands the list in place. Not Mantine `Tooltip`:
 * it pulls Floating UI into the route graph, and the document budget (`D-132`, 250 KB gzip) overflowed by 0.7 KB;
 * the button is also accessible from the keyboard and by touch without hover.
 */
function AllowedValues({ hint }: { readonly hint: UnmatchedTableHint }): JSX.Element {
  const [all, setAll] = useState(false);
  const shown = all ? hint.options : hint.options.slice(0, AllowedValuesShown);
  const rest = hint.options.length - shown.length;
  const methodology = hint.methodologies.join(', ');

  // ✎ integ-ms-script-rules: the script condition is not broken down into values — say so honestly, with its text.
  if (hint.unrecognizedCondition !== null) {
    return (
      <Text size="sm" data-testid="document-unmatched-rows-unrecognized">
        {t('document.unmatchedRows.conditionUnrecognized', { condition: hint.unrecognizedCondition })}
        {methodology.length > 0 && ` · ${t('document.unmatchedRows.methodology', { name: methodology })}`}
      </Text>
    );
  }

  return (
    <Text size="sm" data-testid="document-unmatched-rows-allowed">
      {t('document.unmatchedRows.allowed', { column: hint.columns.join(', '), values: shown.join(', ') })}
      {rest > 0 && (
        <>
          {' '}
          <Anchor
            component="button"
            type="button"
            size="sm"
            onClick={() => setAll(true)}
            data-testid="document-unmatched-rows-allowed-more"
          >
            {t('document.unmatchedRows.allowedMore', { count: String(rest) })}
          </Anchor>
        </>
      )}
      {hint.optionsPart !== null && ` · ${listPartText(hint.optionsPart) ?? ''}`}
      {methodology.length > 0 && ` · ${t('document.unmatchedRows.methodology', { name: methodology })}`}
    </Text>
  );
}
