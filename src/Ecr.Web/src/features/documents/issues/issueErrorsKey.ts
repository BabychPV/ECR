import type { IssueCounts, IssueSummary } from './documentIssuesModel';

/** What the inspector publishes: the summary and, for the table navigator (F361), the same issues per table (`tableInstanceId`). */
export interface PublishedIssues extends IssueSummary {
  readonly tables?: Readonly<Record<string, IssueCounts>>;
}

/**
 * ✎ integ-fx-grid-freshness AC-2 (tester A-02: a red "!" in the header after pasting 3×3, while the inspector says "No issues"): document
 * errors from the Issues MODEL that the inspector puts into the query cache. The header (`SheetFillSummary`) reads the same, not the raw
 * `errorCount` from `tables/status` (which also counts "still recalculating", "results out of date" and findings of just-fixed
 * cells that Issues does not show). There is no request for this key.
 *
 * ✎ fx-issues-counters-1215: the value is `IssueSummary` (`issueSummary`: document and active sheet, errors and warnings),
 * the same summary as for the Issues button and the toast; `null` — the model validation is not there yet.
 */
export const issueErrorsKey = (documentId: number, periodKey: number) => ['document', documentId, periodKey, 'issue-errors'] as const;
