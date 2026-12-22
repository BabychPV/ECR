import type { JSX } from 'react';
import { Badge, Text } from '@mantine/core';
import type { DocumentSummary } from '@/api/types';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { Hint } from '@/shared/ui/Hint';
import { toneFills } from '@/shared/ui/StatusBadge';

/*
 * Document list row marks — shared by the table (`DocumentsPage`) and the board
 * (`DocumentsBoard`, `UI-40`), so the error "pill" and the "eye" are identical in both views.
 */
type IssueSource = Pick<DocumentSummary, 'errorCount' | 'warningCount' | 'issuesAtLeast' | 'modifiedAt' | 'resultsStaleUndetermined'>;

/**
 * Issues of a document in the list: errors and warnings together, the number the Issues panel shows as "Whole document"
 * (`issueTotals`). `null` — not known (nothing was checked, or the reader does not see the whole document), which is not zero.
 */
export function documentIssueTotal(document: Pick<IssueSource, 'errorCount' | 'warningCount'>): number | null {
  return document.errorCount === null || document.errorCount === undefined ? null : document.errorCount + (document.warningCount ?? 0);
}

/** The server hides who changed a document and its counts from a reader who does not see all of it (`DocumentSheetVisibility.For`). */
function isPartlyHidden(document: IssueSource): boolean {
  return document.resultsStaleUndetermined === 'PartiallyHidden' || document.modifiedAt === null || document.modifiedAt === undefined;
}

/** The issue mark of a list row and of a board card: a pill with the number, "0" or "—" with the reason. */
export function DocumentIssues({ document, hideZero = false }: { readonly document: IssueSource; readonly hideZero?: boolean }): JSX.Element | null {
  const total = documentIssueTotal(document);
  if (total === null) {
    return (
      <Hint label={isPartlyHidden(document) ? t('documents.issuesHidden') : t('documents.issuesNotChecked')} focusable>
        <Text span size="sm" c="dimmed" data-issues-unknown="">
          —
        </Text>
      </Hint>
    );
  }
  const atLeast = document.issuesAtLeast === true;
  if (total === 0 && !atLeast) {
    return hideZero ? null : (
      <Text size="sm" c="dimmed">
        {formatNumber(0)}
      </Text>
    );
  }

  return <IssueCount errors={document.errorCount ?? 0} warnings={document.warningCount ?? 0} atLeast={atLeast} />;
}

/**
 * Number of issues — a "pill", as in the mockup (`.count.bad`): red when any of them blocks submission. `atLeast` — the document reads
 * a source document, whose notes only its Issues panel shows: "48+", never an exact 48 next to the panel's 49.
 */
export function IssueCount({ errors, warnings, atLeast }: { readonly errors: number; readonly warnings: number; readonly atLeast: boolean }): JSX.Element {
  const quiet = errors + warnings === 0 ? toneFills.muted : toneFills.warning;
  const numbers = t('documents.issuesHint', { errors, warnings });

  return (
    <Hint label={atLeast ? `${numbers}. ${t('documents.issuesWithoutSource')}` : numbers} focusable>
      <Badge
        size="sm"
        variant="transparent"
        radius="xl"
        c={errors > 0 ? 'var(--ecr-danger)' : quiet.text}
        bg={errors > 0 ? 'var(--ecr-danger-soft)' : quiet.bg}
        ff="monospace"
        data-issue-count={errors + warnings}
      >
        {`${formatNumber(errors + warnings)}${atLeast ? '+' : ''}`}
      </Badge>
    </Hint>
  );
}

/** The quick-view "eye" (`kit.js` → `I.eye`). */
export function EyeIcon(): JSX.Element {
  return (
    <svg
      width={16}
      height={16}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.75}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <path d="M2 12s4-7 10-7 10 7 10 7-4 7-10 7S2 12 2 12zM12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6z" />
    </svg>
  );
}
