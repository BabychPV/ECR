import type { IssueSummary } from './issues/documentIssuesModel';

/**
 * ✎ fx-issues-counters-1215 (human, live b74): the "Validate" toast is computed from the SAME total as the Issues button, the tabs
 * and the header "!" (`issueSummary`), and names both scopes — the whole document and this sheet.
 *
 * ⛔ Until then (b26) the toast merged rule errors from the check response (one period) with Issues items outside rules (the whole
 * document, a snapshot BEFORE the check) and said "Data rules: no errors. Issues still lists 24 error(s)" next to "0 on this sheet ·
 * 49 in document": three numbers, three scopes, none named. Now the toast says "no errors" only when the document
 * really has 0.
 */
export interface ValidationToast {
  readonly color: 'green' | 'statusWarning' | 'statusError';
  readonly key: 'document.validation.summaryErrors' | 'document.validation.summaryWarnings' | 'document.validation.clean';
  readonly params: Readonly<Record<string, string | number>>;
  /** Whether to offer "Show issues". */
  readonly offerIssues: boolean;
}

/**
 * What to say after a manual check:
 * - the document has errors — red: the document (errors, warnings) and this sheet (errors, warnings);
 * - warnings only — yellow, the same scopes;
 * - nothing — green.
 */
export function validationToastFor(summary: IssueSummary, sheetName: string): ValidationToast {
  const params = {
    errors: summary.document.errors,
    warnings: summary.document.warnings,
    sheet: sheetName,
    sheetErrors: summary.sheet.errors,
    sheetWarnings: summary.sheet.warnings,
  };
  if (summary.document.errors > 0) return { color: 'statusError', key: 'document.validation.summaryErrors', params, offerIssues: true };
  if (summary.document.warnings > 0) return { color: 'statusWarning', key: 'document.validation.summaryWarnings', params, offerIssues: true };

  return { color: 'green', key: 'document.validation.clean', params, offerIssues: false };
}
