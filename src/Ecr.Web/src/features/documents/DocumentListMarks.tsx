import type { JSX } from 'react';
import { Badge, Group, Text } from '@mantine/core';
import type { DocumentSummary } from '@/api/types';
import { formatNumber } from '@/shared/format';
import { periodNameOf } from './documentPeriod';
import { t } from '@/shared/i18n';
import { Hint } from '@/shared/ui/Hint';
import { toneFills } from '@/shared/ui/StatusBadge';

/*
 * Document list row marks — shared by the table (`DocumentsPage`) and the board
 * (`DocumentsBoard`, `UI-40`), so the error "pill" and the "eye" are identical in both views.
 */
type IssueSource = Pick<DocumentSummary, 'errorCount' | 'warningCount' | 'issuesAtLeast' | 'modifiedAt' | 'resultsStaleUndetermined'> &
  Partial<Pick<DocumentSummary, 'sourceChangedPeriods' | 'periodKind'>>;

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

/**
 * The issue mark of a list row and of a board card: a pill with the number, "0" or "—" with the reason. A card has no heading "Issues"
 * above the mark, so there (`card`) it names itself, an unknown number is told in words, and an exact zero is left out.
 */
export function DocumentIssues({ document, card = false }: { readonly document: IssueSource; readonly card?: boolean }): JSX.Element | null {
  const total = documentIssueTotal(document);
  if (total === null) {
    const hidden = isPartlyHidden(document);
    const words = hidden ? t('documents.board.issuesHidden') : t('documents.board.issuesNotChecked');

    return (
      <Hint label={hidden ? t('documents.issuesHidden') : t('documents.issuesNotChecked')} focusable>
        <Text span size={card ? 'xs' : 'sm'} c="dimmed" data-issues-unknown="">
          {card ? words : '—'}
        </Text>
      </Hint>
    );
  }
  const inexact = inexactNumber(document);
  if (total === 0 && inexact === null) {
    return card ? null : (
      <Text size="sm" c="dimmed">
        {formatNumber(0)}
      </Text>
    );
  }

  return <IssueCount errors={document.errorCount ?? 0} warnings={document.warningCount ?? 0} inexact={inexact} named={card || inexact !== null} />;
}

/** Why the number is not exact: a few words beside it, the reason and what to do in the hint. */
interface InexactNumber {
  readonly words: string;
  readonly reason: string;
}

/**
 * F85: the server says only that the number may not be exact (`issuesAtLeast`). A source that changed after the approval of a month is an
 * issue of the document that the number leaves out, and a new check does not change that. Else the last check is older than the source
 * or the results. `null` - the number is exact.
 */
function inexactNumber(document: IssueSource): InexactNumber | null {
  if (document.issuesAtLeast !== true) return null;
  const changed = document.sourceChangedPeriods ?? [];
  if (changed.length === 0) return { words: t('documents.issuesNeedCheck'), reason: t('documents.issuesWithoutSource') };
  const months = changed.map((period) => periodNameOf(period, document.periodKind)).join(', ');
  return { words: t('documents.issuesMoreInDocument'), reason: t('documents.issuesMoreInDocumentHint', { months }) };
}

/**
 * Number of issues — a "pill", as in the mockup (`.count.bad`): red when any of them blocks submission. A number that is not exact has
 * words beside it, not a "+": the plus did not say what it means. It is `named` then ("Issues: 2"): "2 more in the document" read as two more.
 */
function IssueCount({ errors, warnings, inexact, named }: { readonly errors: number; readonly warnings: number; readonly inexact: InexactNumber | null; readonly named: boolean }): JSX.Element {
  const quiet = errors + warnings === 0 ? toneFills.muted : toneFills.warning;
  const numbers = t('documents.issuesHint', { errors, warnings });

  const pill = (
    <Badge
      size="sm"
      miw="fit-content"
      variant="transparent"
      radius="xl"
      c={errors > 0 ? 'var(--ecr-danger)' : quiet.text}
      bg={errors > 0 ? 'var(--ecr-danger-soft)' : quiet.bg}
      ff="monospace"
      data-issue-count={errors + warnings}
    >
      {formatNumber(errors + warnings)}
    </Badge>
  );
  if (!named) {
    return (
      <Hint label={numbers} focusable>
        {pill}
      </Hint>
    );
  }

  return (
    <Hint label={inexact === null ? numbers : `${numbers}. ${inexact.reason}`} focusable>
      <Group component="span" display="inline-flex" gap="xs" wrap="wrap">
        <Group component="span" display="inline-flex" gap="xs" wrap="wrap">
          <Text span size="xs" c="dimmed" data-issues-label="">
            {t('documents.issuesLabel')}
          </Text>
          {pill}
          {inexact !== null && (
            <Text span size="xs" c="dimmed" aria-hidden="true">
              ·
            </Text>
          )}
        </Group>
        {inexact !== null && (
          <Text span size="xs" c="dimmed" data-issues-inexact="">
            {inexact.words}
          </Text>
        )}
      </Group>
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
