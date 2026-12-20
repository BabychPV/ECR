/**
 * ✎ integ-issues-freshness AC-2 (human 29.11: "Nothing to fix", yet a yellow "1" next to the table): ONE rule "show this calculation
 * issue to the person" — for the table badge in the navigator (`SheetWorkspace` → `TableNavigator`) and for the
 * Issues list (`buildDocumentIssues`). Before, the badge counted all `calculation-issues` entries, while Issues dropped `RowInactive`
 * (a row dropped by the activity filter D-425 is a note, not an issue), and the numbers diverged on the same data.
 *
 * ⚠ Package C (`integ-row-active-condition`) will change the rule ("row excluded by ALL methodologies") — here and only here:
 * the `personFacing.guard.test.ts` guard ensures both consumers go through this function.
 *
 * ⚠ A module without dependencies: both the grid chunk (navigator) and the lazy inspector take it (`D-132`).
 */

/** Kind of issue for a row dropped by the activity filter (`unmatchedRowsModel.RowInactiveKind`). */
export const RowInactiveIssueKind = 'RowInactive';

/** What must be known about an issue to decide whether to show it to the person. */
export interface PersonFacingCandidate {
  readonly kind: string;
}

/** Whether to show a calculation issue to the person (counters, badges, the Issues list). */
export function isPersonFacingIssue(issue: PersonFacingCandidate): boolean {
  return issue.kind !== RowInactiveIssueKind;
}
