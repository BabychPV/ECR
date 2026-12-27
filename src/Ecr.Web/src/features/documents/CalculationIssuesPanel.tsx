import { useMemo, useState, type JSX } from 'react';
import { Alert, Badge, Button, Collapse, Group, Stack, Text } from '@mantine/core';
import type { DocumentTableDto } from '@/api/types';
import { calcErrorCause, isMark } from '@/features/grid/calcError';
import { formatDateTime } from '@/shared/format/datetime';
import { usePeriodName } from '@/features/documents/documentPeriod';
import { formatCount } from '@/shared/format/plural';
import { language, t } from '@/shared/i18n';
import { Timestamp } from '@/shared/ui/Timestamp';
import { FormulaErrorsBanner } from './FormulaErrorsBanner';
import { UnmatchedRowsBanner, plural } from './UnmatchedRowsBanner';
import {
  buildIssueCauses,
  formulaErrorsTruncated,
  namesOf,
  type IssueCause,
  type IssueTarget,
} from './calculationIssuesPanelModel';
import type { UnmatchedRows } from './useUnmatchedRows';

interface CalculationIssuesPanelProps {
  /** Session user (memory of collapsed nested lists). */
  readonly userId?: number | undefined;
  /** ✎ D-565: the document — so a StepError row opens the recorded step that failed. */
  readonly documentId?: number | undefined;
  readonly periodKey: number;
  readonly rows: UnmatchedRows;
  /** All document tables for the period: names, instance for the jump. */
  readonly tables: readonly DocumentTableDto[];
  /** Open a cell/row in the grid (the same path as "Go to cell"). */
  readonly onOpenCell: (tableInstanceId: number, rowKey: string, columnCode: string | null) => void;
  /**
   * "Open HSE400": jump to the year's HSE400 document; `false` — the document was not found (the panel says so).
   * Without a handler there is no button.
   */
  readonly onOpenSourceDocument?: ((templateCode: string | null) => Promise<boolean>) | undefined;
  /**
   * ✎ B80 N4: "Open HSE400" of a source cause — jump to the source document's month (`/documents/{id}?periodKey=…`).
   * Only when the reader can open the source (`sourceDocumentId` ≠ `null`); without a handler there is no button.
   */
  readonly onOpenSource?: ((documentId: number, periodKey: number) => void) | undefined;
  readonly narrow?: boolean;
}

/** "N months" (B80: badge of a source cause); keys as literals — catalog guard. */
function monthsText(count: number): string {
  let category: string;
  try {
    category = new Intl.PluralRules(language() === 'kz' ? 'kk' : language()).select(count);
  } catch {
    category = count === 1 ? 'one' : 'other';
  }
  const params = { count: String(count) };
  if (category === 'one') return t('document.calcIssues.months.one', params);
  if (category === 'few') return t('document.calcIssues.months.few', params);

  return t('document.calcIssues.months.other', params);
}

/**
 * "N cells" in the interface language (`Intl.PluralRules`; keys as literals — catalog guard). ✎ F13 P3-3: `atLeast` —
 * the list is truncated by the server, the count is a lower bound: "N+ cells" (plural form).
 */
function cellsText(count: number, atLeast = false): string {
  let category: string;
  try {
    category = atLeast ? 'other' : new Intl.PluralRules(language() === 'kz' ? 'kk' : language()).select(count);
  } catch {
    category = count === 1 ? 'one' : 'other';
  }
  const params = { count: atLeast ? `${String(count)}+` : String(count) };
  if (category === 'one') return t('document.calcIssues.cells.one', params);
  if (category === 'few') return t('document.calcIssues.cells.few', params);

  return t('document.calcIssues.cells.other', params);
}

/** Cause heading — in human words, without formulas and codes. */
function causeTitle(cause: IssueCause): string {
  switch (cause.kind) {
    case 'sourceProjectMissing':
      // ✎ hse400-direct-ref AC-4 (P-1130-HSE400-NOSRC): DOCVALUE, but the project has no HSE400 — there is no data, submission is blocked.
      return t('document.calcIssues.source.projectMissing.title', { months: namesOf(cause.subjects, 4) });
    case 'sourceNotApproved':
      return t('document.calcIssues.source.notApproved.title', { months: namesOf(cause.subjects, 4) });
    case 'sourceChanged':
      if (cause.source !== undefined && cause.source.approvedSheets.length > 0) {
        return t('document.calcIssues.source.changedSheet.title', { months: namesOf(cause.subjects, 4), sheets: cause.source.approvedSheets.join(', ') });
      }
      // ✎ F5-R (D-570): the Any link — the source's DATA changed (not its approval).
      return (cause.source?.sourceChangedAt ?? null) !== null
        ? t('document.calcIssues.source.changedData.title', { months: namesOf(cause.subjects, 4) })
        : t('document.calcIssues.source.changed.title', { months: namesOf(cause.subjects, 4) });
    case 'sourceOutdated':
      return t('document.calcIssues.source.outdated.title', { months: namesOf(cause.subjects, 4) });
    case 'sourceOutdatedClosed':
      return t('document.calcIssues.source.outdatedClosed.title', { months: namesOf(cause.subjects, 4) });
    case 'sourceEmptyMonth':
      return t('document.calcIssues.source.emptyMonth.title', { months: namesOf(cause.subjects, 4) });
    case 'sourceAmbiguous':
      // ✎ fx-source-stream-ambiguous-text: the cause is the table-selection condition in the formula, not the source document.
      return t('document.calcIssues.source.ambiguous.title', { months: namesOf(cause.subjects, 4) });
    case 'sourceOther':
      return t('document.calcIssues.source.other.title', { months: namesOf(cause.subjects, 4) });
    case 'sourceDocument':
      return cause.subjects.length > 0
        ? t('document.calcIssues.hse400.title', { count: String(cause.subjects.length) })
        : t('document.calcIssues.hse400.titleAny');
    case 'formula':
      return t('document.calcIssues.formula.title', { cause: calcErrorCause(cause.errorCode ?? '') });
    case 'approvedNumber':
      return t('document.calcIssues.approvedNumber.title');
    case 'notCalculated':
      return t('document.calcIssues.notCalculated.title');
    case 'yearNumber':
      return t('document.calcIssues.yearNumber.title');
    case 'blocked':
      return t('document.calcIssues.blocked.title');
    case 'missingInputs':
      return t('document.calcIssues.missingInputs.title', { rows: plural('document.unmatchedRows.rows', cause.count) });
    case 'inputsByMonth':
      return t('document.calcIssues.inputsByMonth.title', { rows: plural('document.unmatchedRows.rows', cause.count) });
    case 'rejected':
      return t('document.calcIssues.rejected.title', { rows: plural('document.unmatchedRows.rows', cause.count) });
    case 'unmatched':
      return t('document.calcIssues.unmatched.title', { rows: plural('document.unmatchedRows.rows', cause.count) });
    case 'stepError':
      return t('document.calcIssues.stepError.title', { rows: plural('document.unmatchedRows.rows', cause.count) });
    case 'yearHeld':
    case 'yearHeldMethodology':
    case 'yearOutdated':
      return t('inspector.issues.calc.yearHeld.problem', { columns: namesOf(cause.indicators, 4) });
    case 'yearMissing':
      return t('inspector.issues.calc.yearMissing.problem', { columns: namesOf(cause.indicators, 4) });
    case 'inactive':
      return t('document.calcIssues.inactive.title', { rows: plural('document.unmatchedRows.rows', cause.count) });
  }
}

/** Cause subrow: what exactly (fuel), which indicators, where (tables). */
function causeDetail(cause: IssueCause): string {
  // ✎ B80 N4: months are already in the heading; the subrow has only the source document (an unavailable one — a separate note in the row).
  if (cause.source !== undefined) return cause.source.label ?? '';
  if (cause.kind === 'yearMissing') return t('inspector.issues.calc.yearMissing.why', { months: cause.subjects.join(', ') });
  if (cause.kind === 'yearOutdated') return t('inspector.issues.calc.yearOutdated.why', { months: cause.subjects.join(', ') });
  if (cause.kind === 'yearHeldMethodology' && cause.subjects.length > 0) {
    return t('inspector.issues.calc.yearHeld.whyMethodology', { months: cause.subjects.join(', ') });
  }
  if (cause.kind === 'yearHeld' || cause.kind === 'yearHeldMethodology') {
    return cause.subjects.length > 0
      ? t('inspector.issues.calc.yearHeld.why', { months: cause.subjects.join(', ') })
      : t('inspector.issues.calc.yearHeld.whyReleased');
  }
  const parts: string[] = [];
  if (cause.subjects.length > 0) parts.push(namesOf(cause.subjects));
  if (cause.unit === 'cells' && cause.indicators.length > 0) {
    parts.push(
      t('document.calcIssues.indicators', {
        count: String(cause.indicators.length),
        names: namesOf(cause.indicators),
      }),
    );
  }
  if (cause.tables.length > 0) {
    parts.push(
      cause.tables.length === 1
        ? cause.tables[0]!
        : t('document.calcIssues.inTables', { tables: plural('document.unmatchedRows.tables', cause.tables.length) }),
    );
  }
  // ✎ F13 P3-4 (mockup: "fill in the marked cells"): what to do — only where the action is in the grid itself (inputs are missing,
  // the category is not determined). For HSE400 the action is "Open HSE400", for rows without a rule — change the code (in details).
  if (cause.kind === 'missingInputs' || cause.kind === 'rejected') parts.push(t('document.calcIssues.fillMarked'));

  return parts.join(' · ');
}

/**
 * ✎ B78 (human 13.11, approved mockup `.sync-local\reports\B78-calc-issues-mockup.md`): ONE "Calculation
 * issues" panel instead of two banners ("Formula errors" and "Some rows are not included").
 *
 * - Heading: "Calculation for <month> not completed · submission blocked" (there are formula errors) and the run time.
 * - One row per CAUSE (not per cell) with a count badge and human names (fuel by name, not Id).
 * - Actions: "Open HSE400" — only when the cause is in the HSE400 composition; "Show cells/rows" — jump to the first
 *   cell of the cause (the rest are marked in the grid) and expanded details with the list.
 * - Formulas, codes, cell lists and row numbers — only in the collapsed "Technical details" (the former banners, embedded).
 *
 * ⛔ Tone: there is a formula error — `statusError` (blocks submission); only rows outside the calculation — `brand` (information).
 */
export function CalculationIssuesPanel({
  userId,
  documentId,
  periodKey,
  rows,
  tables,
  onOpenCell,
  onOpenSourceDocument,
  onOpenSource,
  narrow = false,
}: CalculationIssuesPanelProps): JSX.Element | null {
  const periodName = usePeriodName();
  const causes = useMemo(() => buildIssueCauses(rows, tables), [rows, tables]);
  const [details, setDetails] = useState(false);
  // ✎ F13 P3-2: summary of "Open HSE400" — the document is missing or could not be opened (API refusal).
  const [sourceOpenState, setSourceOpenState] = useState<'idle' | 'pending' | 'notFound' | 'failed'>('idle');

  if (causes.length === 0) return null;

  // ✎ B80 N4: an unapproved source month also blocks submission and approval (`sourceMonthNotApproved`).
  const blocking =
    rows.formulaErrors.some((error) => !isMark(error)) ||
    causes.some((cause) => cause.kind === 'sourceNotApproved' || cause.kind === 'sourceProjectMissing');
  const truncated = formulaErrorsTruncated(rows);
  const period = periodName(periodKey);
  // ✎ W15z M4: the "year" document draws the panel for EACH month with problems — the details id is per period (no duplicates).
  const detailsId = `document-calc-issues-details-${String(periodKey)}`;

  const show = (target: IssueTarget | null): void => {
    setDetails(true);
    if (target !== null) onOpenCell(target.tableInstanceId, target.rowKey, target.columnCode);
  };

  // ✎ no-hardcode PR11 (review L #1286): the source template's document that the server named for this cause.
  const openSource = async (templateCode: string | null): Promise<void> => {
    if (onOpenSourceDocument === undefined) return;
    setSourceOpenState('pending');
    try {
      setSourceOpenState((await onOpenSourceDocument(templateCode)) ? 'idle' : 'notFound');
    } catch {
      setSourceOpenState('failed');
    }
  };

  return (
    <Alert
      color={blocking ? 'statusError' : 'brand'}
      variant="light"
      py="xs"
      data-testid="document-calc-issues"
      data-blocking={blocking ? 'true' : 'false'}
      data-period={periodKey}
    >
      <Group justify="space-between" wrap="wrap" gap="xs" align="baseline">
        {/* ⚠ `role="status"` — on the heading text: Mantine `Alert` does not accept its own `role` (always `alert`). */}
        <Text size="sm" fw={600} role="status" data-testid="document-calc-issues-title" flex={1} miw={0}>
          {blocking
            ? t('document.calcIssues.titleBlocked', { period })
            : t('document.calcIssues.title', { period })}
        </Text>
        {rows.finishedAt !== null && (
          <Text size="xs" c="dimmed" data-testid="document-calc-issues-updated">
            {t('document.unmatchedRows.lastRun', { time: formatDateTime(rows.finishedAt) })}
          </Text>
        )}
      </Group>

      <Stack role="list" gap="xs" mt="xs" aria-label={t('document.calcIssues.listLabel')}>
        {causes.map((cause) => {
          const title = causeTitle(cause);
          const detail = causeDetail(cause);
          const atLeast = cause.unit === 'cells' && truncated;
          const badge =
            cause.unit === 'cells'
              ? cellsText(cause.count, atLeast)
              : cause.unit === 'months'
                ? monthsText(cause.count)
                : cause.unit === 'issues'
                ? formatCount(cause.count, 'document.issuesCount')
                : plural('document.unmatchedRows.rows', cause.count);
          const source = cause.source;
          const sourceId = source?.documentId ?? null;

          return (
            <Group
              role="listitem"
              key={cause.key}
              gap="sm"
              wrap="wrap"
              align="flex-start"
              data-testid="document-calc-issue"
              data-kind={cause.kind}
              data-count={cause.count}
            >
              <Badge
                variant="light"
                color={
                  cause.unit === 'rows' ||
                  cause.unit === 'issues' ||
                  cause.kind === 'approvedNumber' ||
                  cause.kind === 'notCalculated' ||
                  cause.kind === 'yearNumber'
                    ? 'brand'
                    : 'statusError'
                }
                miw={88}
                style={{ flexShrink: 0 }}
                data-testid="document-calc-issue-count"
                data-at-least={atLeast ? 'true' : undefined}
              >
                {badge}
              </Badge>
              {/* ✎ docvalue-missing-message: in the inspector's narrow column the text collapsed to 1 character — minimum width 12rem, then the buttons wrap. */}
              <div style={{ flex: '1 1 12rem', minWidth: 'min(12rem, 100%)' }}>
                <Text size="sm" fw={500} data-testid="document-calc-issue-title">
                  {title}
                </Text>
                {detail.length > 0 && (
                  <Text size="xs" c="dimmed" data-testid="document-calc-issue-detail">
                    {detail}
                  </Text>
                )}
                {source !== undefined && source.documentId === null && (
                  <Text size="xs" c="dimmed" data-testid="document-calc-issue-source-unavailable">
                    {t('document.calcIssues.source.unavailable')}
                  </Text>
                )}
                {cause.kind === 'sourceChanged' && source !== undefined && (
                  <Text size="xs" c="dimmed" data-testid="document-calc-issue-source-dates">
                    {source.sourceApprovedAt !== null && (
                      <>
                        {t('document.calcIssues.source.sourceApprovedAt')} <Timestamp value={source.sourceApprovedAt} />
                        {' · '}
                      </>
                    )}
                    {source.sourceChangedAt !== null && (
                      <>
                        {t('document.calcIssues.source.sourceChangedAt')} <Timestamp value={source.sourceChangedAt} />
                        {' · '}
                      </>
                    )}
                    {t('document.calcIssues.source.approvedAt')} <Timestamp value={source.approvedAt} />
                  </Text>
                )}
                {/* ✎ F5-R (D-570, P-1122-4): what to do — review, return to work or recalculate "with approved" (B80 N5). */}
                {cause.kind === 'sourceChanged' && (
                  <Text size="xs" data-testid="document-calc-issue-source-hint">
                    {source !== undefined && source.approvedSheets.length > 0
                      ? t('document.calcIssues.source.changedSheet.hint')
                      : t('document.calcIssues.source.changed.hint')}
                  </Text>
                )}
                {cause.kind === 'sourceDocument' && sourceOpenState === 'notFound' && (
                  <Text size="xs" data-testid="document-calc-issue-source-document-missing">
                    {t('document.calcIssues.hse400NotFound', { year: String(Math.trunc(periodKey / 100)) })}
                  </Text>
                )}
                {cause.kind === 'sourceDocument' && sourceOpenState === 'failed' && (
                  <Text size="xs" fw={600} role="alert" data-testid="document-calc-issue-source-document-failed">
                    {t('document.calcIssues.hse400OpenFailed')}
                  </Text>
                )}
              </div>
              <Group gap="xs" wrap="nowrap" style={{ flexShrink: 0 }}>
                {cause.kind === 'sourceDocument' && onOpenSourceDocument !== undefined && (
                  <Button
                    size="xs"
                    variant="light"
                    data-testid="document-calc-issue-open-source-document"
                    loading={sourceOpenState === 'pending'}
                    aria-label={`${title} · ${t('document.calcIssues.openHse400')}`}
                    onClick={() => void openSource(cause.sourceTemplateCode ?? null)}
                  >
                    {t('document.calcIssues.openHse400')}
                  </Button>
                )}
                {source !== undefined && sourceId !== null && onOpenSource !== undefined && (
                  <Button
                    size="xs"
                    variant="light"
                    data-testid="document-calc-issue-open-source"
                    aria-label={`${title} · ${t('document.calcIssues.openHse400')}`}
                    onClick={() => onOpenSource(sourceId, source.periodKey)}
                  >
                    {t('document.calcIssues.openHse400')}
                  </Button>
                )}
                {cause.target !== null && (
                  <Button
                    size="xs"
                    variant="subtle"
                    data-testid="document-calc-issue-show"
                    aria-label={`${title} · ${cause.unit === 'cells' ? t('document.calcIssues.showCells') : t('document.calcIssues.showRows')}`}
                    onClick={() => show(cause.target)}
                  >
                    {cause.unit === 'cells' ? t('document.calcIssues.showCells') : t('document.calcIssues.showRows')}
                  </Button>
                )}
              </Group>
            </Group>
          );
        })}
      </Stack>

      <Button
        variant="subtle"
        size="xs"
        mt="xs"
        aria-expanded={details}
        aria-controls={detailsId}
        onClick={() => setDetails((open) => !open)}
        data-testid="document-calc-issues-details-toggle"
      >
        {details ? `▴ ${t('document.calcIssues.details')}` : `▾ ${t('document.calcIssues.details')}`}
      </Button>
      <Collapse in={details} id={detailsId}>
        <Stack gap="sm" mt="xs">
          {rows.formulaErrors.length > 0 && (
            <FormulaErrorsBanner
              embedded
              userId={userId}
              errors={rows.formulaErrors}
              total={rows.formulaErrorTotal}
              tables={tables}
              onOpenCell={onOpenCell}
            />
          )}
          {rows.issues.length > 0 && (
            <UnmatchedRowsBanner
              embedded
              userId={userId}
              rows={rows}
              tables={tables}
              onOpenRow={onOpenCell}
              narrow={narrow}
              documentId={documentId}
              periodKey={periodKey}
            />
          )}
        </Stack>
      </Collapse>
    </Alert>
  );
}
