import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import { atLineStart, rowKeyText } from '@/features/grid/rowKeyText';
import { localized } from '@/shared/i18n/localized';
import { isHeaderFinding } from './headerFinding';

/**
 * Model of the document inspector's Issues tab (`UI-25`, mockup
 * `docs/design/hybrid/screen-document.js` → `renderInspector`, KIT.md §4 `.aside`).
 *
 * ⛔ SECURITY (P1, hidden sheet). A group is built ONLY for a table that the
 * server returned in the document structure (`GET …/tables`), i.e. for a table
 * of a sheet the person can see. An issue with a `tableDefId` that is not in the structure
 * is not shown and is NOT counted: neither its text, nor the table name, nor
 * the counter. Otherwise a server that (still) returns issues of the whole document would show
 * through the inspector the number and text of problems of a hidden sheet. This is the second
 * line of defence — the first is on the server (`lane/analiz/sec-docs-hidden-sheet-scope`).
 *
 * ⚠ Per-sheet aggregates are not computed here at all: the counter is the number of
 * SHOWN issues, not a sum over the document.
 */

/** One issue in a group. */
export interface InspectorIssue {
  readonly finding: ValidationFindingDto;
  /** `false` — a row without navigation (a document-level finding without an address, e.g. `ECR-SUB-4221`). */
  readonly navigable: boolean;
  /** Position in the server list — a stable render key. */
  readonly index: number;
}

/** A group = one table (mockup: `group-h` with the table name and count). */
export interface InspectorIssueGroup {
  /** `header` — findings of the document header (`tableDefId` 0); the group name is given by the component (i18n). */
  readonly kind: 'table' | 'header';
  readonly tableDefId: number;
  readonly sheetCode: string;
  readonly title: string;
  readonly issues: readonly InspectorIssue[];
}

/** Summary for the "K issues" button and the tab counter. */
export interface InspectorIssueCounts {
  readonly all: number;
  readonly errors: number;
  readonly warnings: number;
}

// The header finding is in its own module: the document page needs it too (`D-132`).
export { HeaderFindingRule, isHeaderFinding } from './headerFinding';

/** Final submit failure with hidden issues (`tableDefId` 0) — without navigation. */
const SubmitBlockedRule = 'ECR-SUB-4221';

/** Table name for the group heading: number (code) and localized name. */
export function tableTitleOf(table: DocumentTableDto): string {
  const name = localized(table.tableNameL10n);

  return name.length > 0 ? `${table.tableCode} ${name}` : table.tableCode;
}

/**
 * Issues grouped by tables, in the order of the document's tables (sheet,
 * then table) — the same way the person sees them paging through the grids.
 *
 * ⚠ A table with several instances (dynamic copies) is one group: the address
 * of an issue is `tableDefId`, not the instance.
 */
export function groupIssues(
  messages: readonly ValidationFindingDto[],
  tables: readonly DocumentTableDto[],
): InspectorIssueGroup[] {
  const visible = new Map<number, DocumentTableDto>();

  for (const table of tables) {
    if (!visible.has(table.tableDefId)) visible.set(table.tableDefId, table);
  }

  const byTable = new Map<number, InspectorIssue[]>();
  const headerIssues: InspectorIssue[] = [];

  messages.forEach((finding, index) => {
    // Document level: only TWO known rules with `tableDefId` 0; any other
    // zero-id issue is, as before, not shown.
    if (finding.tableDefId === 0) {
      if (isHeaderFinding(finding)) headerIssues.push({ finding, index, navigable: true });
      else if (finding.ruleCode === SubmitBlockedRule) headerIssues.push({ finding, index, navigable: false });
      return;
    }

    // ⛔ The table is not among the visible ones — the issue does not exist for this person.
    if (!visible.has(finding.tableDefId)) return;

    const list = byTable.get(finding.tableDefId) ?? [];
    list.push({ finding, index, navigable: true });
    byTable.set(finding.tableDefId, list);
  });

  const tableGroups = [...byTable.entries()]
    .map(([tableDefId, issues]) => {
      const table = visible.get(tableDefId) as DocumentTableDto;

      return {
        kind: 'table' as const,
        tableDefId,
        sheetCode: table.sheetCode,
        title: tableTitleOf(table),
        // ⚠ Errors before warnings: the first thing to fix is what
        // will not let the sheet be submitted.
        issues: [...issues].sort(
          (a, b) => severityRank(a.finding.severity) - severityRank(b.finding.severity) || a.index - b.index,
        ),
        order: [table.sheetOrdinal, table.tableOrdinal] as const,
      };
    })
    .sort((a, b) => a.order[0] - b.order[0] || a.order[1] - b.order[1])
    .map(({ order: _order, ...group }): InspectorIssueGroup => group);

  if (headerIssues.length === 0) return tableGroups;

  // The header group goes BEFORE the table groups; errors before warnings, as everywhere.
  const header: InspectorIssueGroup = {
    kind: 'header',
    tableDefId: 0,
    sheetCode: '',
    title: '',
    issues: headerIssues.sort(
      (a, b) => severityRank(a.finding.severity) - severityRank(b.finding.severity) || a.index - b.index,
    ),
  };

  return [header, ...tableGroups];
}

function severityRank(severity: string): number {
  return severity === 'Error' ? 0 : 1;
}

/** Counters only over the SHOWN groups (see the module comment). */
export function countIssues(groups: readonly InspectorIssueGroup[]): InspectorIssueCounts {
  let errors = 0;
  let all = 0;

  for (const group of groups) {
    for (const issue of group.issues) {
      all += 1;
      if (issue.finding.severity === 'Error') errors += 1;
    }
  }

  return { all, errors, warnings: all - errors };
}

/**
 * Issue address chip (mockup: `R4 · C3`).
 *
 * ⚠ The mockup prints row and column POSITIONS; the server returns the row KEY and the column
 * CODE (`ValidationFindingDto`), and those are what stand in the template and the log.
 * The client could compute the position only from a table slice, which the inspector does not have
 * (and should not: the slice lives in the grid chunk). So the chip is keys.
 * An issue for the whole table (no row) gets a dash, not emptiness.
 */
export function addressChip(rowKey: string | null, columnCode: string | null, rowLabel?: string | null): string {
  // ✎ b17 e2e: a service key without a number gave "this row"; the grid's row label ("Row N"/name) is a more precise address.
  // The grid label "row N" (mid-sentence in the permit history) — at the chip start capitalised: "Row N".
  // ✎ DOCUX (live pass 27.11): the grid label — ALWAYS when present, not only for a GUID: a generated key of a dynamic
  // row ("p1-T3_00-0018") is not a human-readable code either, and the formula row of the same cell said "Row 18". The technical key is
  // only in Info ("Technical address").
  const label = rowLabel ? atLineStart(rowLabel) : null;
  const row = rowKey === null ? '—' : (label ?? rowKeyText(rowKey));

  return `${row} · ${columnCode ?? '—'}`;
}

/**
 * Table counter from status (`BE-10`): `null` — "not checked" or
 * "hidden", and this is NOT zero. Zero in place of unknown is a lie that
 * people rely on when submitting reports.
 */
export function countOrDash(value: number | null | undefined): string {
  return value === null || value === undefined ? '—' : String(value);
}
