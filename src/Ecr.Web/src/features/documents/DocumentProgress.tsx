import type { JSX } from 'react';
import { Anchor, Group, Text } from '@mantine/core';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { formatCount } from '@/shared/format/plural';
import { t } from '@/shared/i18n';
import { NoApprovalChip } from './NoApprovalChip';
import { SheetFillSummary } from './SheetFillSummary';

/** Document sheet for the state strip. */
export interface ProgressSheet {
  readonly code: string;
  readonly name: string;
  readonly state: string;
}

/** Remarks of the last check; `null` — the document was not checked yet or reading failed. */
export interface ProgressIssues {
  readonly errors: number;
  readonly total: number;
}

interface DocumentProgressProps {
  readonly documentId: number;
  readonly periodKey: number;
  readonly sheets: readonly ProgressSheet[];
  readonly activeCode: string;
  readonly issues: ProgressIssues | null;
  /** Go to the remarks panel. */
  readonly onShowIssues: () => void;
  /**
   * ✎ B143 (B75): a template version «without submission and approval» (`DocumentSummary.workflowMode = 'None'`) —
   * instead of the sheet state the «No approval» mark is shown.
   */
  readonly workflowOff?: boolean;
  /**
   * ✎ b14 documents-board-yearly (human 25.11: «Sheet: Draft» without a month — unclear whose state it is): WHOSE state is in the chip —
   * «September 2026», «September 2026 · Reopened for this document» or «Year 2026» for a «year» document.
   */
  readonly stateScope?: string | undefined;
  /** ✎ doc-head-a2 (mockup A″): the sheet state is already said by the header chip (`MonthHead`) — do not show «This sheet: …» here. */
  readonly hideState?: boolean | undefined;
  /** ✎ b14: the state to show instead of the tab state (a «year» document — aggregated over started months). */
  readonly stateOverride?: string | undefined;
}

/**
 * Document progress in one row (UI-15; mockup `docs/design/hybrid/screen-document.js`:
 * `renderState` — the «Sheet: Draft» chip, `E.SegmentBar` of sheets, `renderProgress` —
 * «68 of 91 tables filled · 7 issues»).
 *
 * ⛔ The number of remarks — only when the check was run and read
 * (`issues === null` → nothing, not «0»): «we do not know» and «no violations» are
 * different answers (`A7-28`, `summarize().hasErrors === null`).
 *
 * ⚠ Colour — only for problems (KIT §1 item 3): the link is red when there are errors,
 * yellow — only warnings; «No issues» — neutral.
 */
export function DocumentProgress({
  documentId,
  periodKey,
  sheets,
  activeCode,
  issues,
  onShowIssues,
  workflowOff = false,
  stateScope,
  stateOverride,
  hideState = false,
}: DocumentProgressProps): JSX.Element {
  const active = sheets.find((sheet) => sheet.code === activeCode);

  return (
    <Group gap="sm" wrap="wrap" data-testid="document-progress" style={{ rowGap: 'var(--mantine-spacing-xs)' }}>
      {workflowOff && <NoApprovalChip />}

      {!workflowOff && !hideState && active !== undefined && (
        <Group gap="xs" wrap="nowrap">
          <Text size="xs" c="dimmed">
            {t('document.sheetStateLabel')}
          </Text>
          {stateOverride === undefined ? (
            <StatusBadge kind="sheet" state={active.state} />
          ) : (
            <StatusBadge kind="sheet" state={stateOverride} />
          )}
          {stateScope !== undefined && stateScope.length > 0 && (
            <Text size="xs" c="dimmed" data-testid="document-sheet-state-scope">
              · {stateScope}
            </Text>
          )}
        </Group>
      )}

      {/* TODO(UI-15): `SegmentBar` of sheets — from `shared/ui/SegmentBar` of the group 3 line
          (UI-19), as soon as its commit is in `dev/integration`; we do not make our own copy here
          (one component for two lines). */}

      <SheetFillSummary documentId={documentId} periodKey={periodKey} />

      {issues !== null &&
        (issues.total === 0 ? (
          <Text size="xs" c="dimmed" data-testid="document-issues-link">
            {t('document.noIssues')}
          </Text>
        ) : (
          <Anchor
            component="button"
            type="button"
            size="xs"
            fw={500}
            c={issues.errors > 0 ? 'statusError' : 'statusWarning'}
            onClick={onShowIssues}
            data-testid="document-issues-link"
          >
            {formatCount(issues.total, 'document.issuesCount')}
          </Anchor>
        ))}
    </Group>
  );
}
