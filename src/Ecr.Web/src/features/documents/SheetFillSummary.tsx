import type { JSX } from 'react';
import { Badge, Group, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { summarize, useTableStatus } from '@/features/documents/api';
import { t } from '@/shared/i18n';
import { Hint } from '@/shared/ui/Hint';
import { requestIssuesTab } from './notices/useOpenStatus';
import type { IssueSummary } from './issues/documentIssuesModel';
import { issueErrorsKey } from './issues/issueErrorsKey';

/** Which document and for which period to summarize. */
interface SheetFillSummaryProps {
  /** Document. */
  documentId: number;

  /** Period; table instances exist separately for each (`R-A6`). */
  periodKey: number;
}

/**
 * "Tables filled completely: 68 of 91" above the sheet tree and the error mark
 * (`BE-10`).
 *
 * ✎ `U-06`: before this commit there was a BARE fraction here, without a single word, and
 * the reason was process-related — a new catalog key would have meant an edit to
 * `09-seed.sql`, which was then held by another open PR. The reason went away, but
 * the debt stayed, and it cost exactly what it should have: on a document
 * filled to ~90 %, the main indicator read as "nothing entered".
 * The fraction counts TABLES FILLED COMPLETELY — a table with 710 filled
 * cells out of 774 does not make it into the numerator at all, and without these words "0 / 91"
 * cannot be read correctly even by guessing. So the caption names not
 * "fill rate" but exactly what is counted: `document.tablesFilledInDocument`.
 *
 * ⛔ The error mark is NOT drawn until the document has been checked. Gray state and
 * green are different answers: "we don't know" and "no violations". Showing the second
 * instead of the first is the same untruth as `A7-28`.
 *
 * ✎ fx-issues-counters-1215 (person, live b74: a red "!" next to "fully filled: 0" without explanation): the mark is a button with
 * a name ("24 errors in document"), a tooltip (document and this sheet, errors and warnings — the same total as
 * Issues) and leads to Issues.
 */
export function SheetFillSummary({ documentId, periodKey }: SheetFillSummaryProps): JSX.Element | null {
  const status = useTableStatus(documentId, periodKey);
  // ✎ integ-fx-grid-freshness AC-2 (tester A-02): errors from the Issues model (put in by the inspector) — the same number the person sees
  // in Issues; the raw `errorCount` of tables — only while there is no model (the inspector or the check is still loading).
  const model = useQuery<IssueSummary | null>({ queryKey: issueErrorsKey(documentId, periodKey), enabled: false }).data;

  if (status.data === undefined) {
    return null;
  }

  const summary = summarize(status.data);
  // Not checked (`null`) — no mark by the model either: "we don't know" does not become "there are errors".
  const hasErrors = model == null ? summary.hasErrors === true : summary.hasErrors !== null && model.document.errors > 0;

  // ⚠ `R-13`: nothing to fill (all formula-based, closed, or no rows) —
  // the fraction "0 of 0" says nothing and is not shown; the error mark, if
  // there is one, stays.
  if (summary.total === 0 && !hasErrors) {
    return null;
  }

  const label = model == null ? t('document.issueErrors.unknown') : t('document.issueErrors.chip', { count: model.document.errors });
  const hint =
    model == null
      ? t('document.issueErrors.unknownHint')
      : t('document.issueErrors.hint', {
          errors: model.document.errors,
          warnings: model.document.warnings,
          sheetErrors: model.sheet.errors,
          sheetWarnings: model.sheet.warnings,
        });

  return (
    <Group gap="xs" data-testid="sheet-fill-summary">
      {summary.total > 0 && (
        // ✎ UI-15: small caption in the header progress row (mockup `.dp-l`), not a heading.
        // ✎ 12.11 (U3): next to "completely" — how many tables have data, and a tooltip explaining what "completely" means
        // (every input cell, optional ones too): "0 of 49" on a document with data read as "nothing entered".
        <Hint label={t('document.tablesFilledHint')} focusable>
          <Text size="xs" c="dimmed" data-testid="sheet-fill-count">
            {t('document.tablesFilledInDocument', {
              withData: summary.withData,
              filled: summary.filled,
              total: summary.total,
            })}
          </Text>
        </Hint>
      )}

      {hasErrors && (
        <Hint label={hint}>
          <Badge
            component="button"
            type="button"
            size="sm"
            color="statusError"
            variant="light"
            tt="none"
            style={{ cursor: 'pointer' }}
            onClick={requestIssuesTab}
            data-testid="sheet-fill-error-dot"
            data-issue-errors={model == null ? undefined : model.document.errors}
          >
            {`! ${label}`}
          </Badge>
        </Hint>
      )}
    </Group>
  );
}
