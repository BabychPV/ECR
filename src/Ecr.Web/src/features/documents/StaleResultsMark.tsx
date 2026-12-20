import type { JSX } from 'react';
import { Badge } from '@mantine/core';
import { formatDateTime } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import { Hint } from '@/shared/ui/Hint';
import { toneFills } from '@/shared/ui/StatusBadge';

interface StaleResultsMarkProps {
  /** Since when it is stale (`DocumentSummary.resultsStaleSince`); `null` — the server does not name it. */
  readonly since?: string | null | undefined;
}

/**
 * "Results stale" badge in the list row (RC14-D, `DocumentSummary.resultsStale === true`).
 *
 * ⚠ The structure is as in `LateEditsMark`: a word in the `warning` tone from `toneFills` (the pair is already contrast-measured in both
 * themes), the explanation through `<Hint focusable>`, not `title`. The label is the same key as in the document card
 * (`documents.methodologyResultsStale`): one phenomenon — one word on all screens.
 * ⛔ Drawn ONLY for `resultsStale === true`: `null` (narrowed access) and `false` have no badge
 * (✎ D-446: narrowed access is explained by `StaleResultsUndeterminedMark` below).
 * ⚠ The `docs/design/hybrid/` layout has no staleness badge (a layout gap): the default — the tone of the status row.
 */
export function StaleResultsMark({ since }: StaleResultsMarkProps): JSX.Element {
  const fill = toneFills.warning;
  const hint =
    since === null || since === undefined
      ? t('document.staleResults.hint')
      : t('document.staleResults.hintSince', { date: formatDateTime(since) });

  return (
    <Hint label={hint} focusable>
      <Badge
        size="sm"
        miw="fit-content"
        variant="transparent"
        c={fill.text}
        styles={{ root: { textTransform: 'none', letterSpacing: 'normal', fontWeight: 500, paddingInline: 0 } }}
        data-results-stale="true"
      >
        {t('documents.methodologyResultsStale')}
      </Badge>
    </Hint>
  );
}

/**
 * ✎ D-446: the mark "result freshness is not determined" — `DocumentSummary.resultsStaleUndetermined ===
 * 'PartiallyHidden'`: staleness for the period is computed, but part of the document is closed to the reader (a grant document
 * with hidden parts or a role narrowing in the project), so the server does not return it (`resultsStale === null`).
 *
 * ⚠ The `muted` tone, not `warning`: this is not an alarm "stale", but an explanation of why there is no mark; the pair from `toneFills`
 * (the same table as in `<StatusBadge>`). Structure and place — as in `StaleResultsMark`: the same word badge next to
 * the time, so the row does not jump; the explanation — through `<Hint focusable>` (from the keyboard and for the screen reader), not `title`.
 * ⛔ Without a period (`resultsStaleUndetermined === null`) there is no mark: "no period" is explained by the client elsewhere.
 */
export function StaleResultsUndeterminedMark(): JSX.Element {
  const fill = toneFills.muted;

  return (
    <Hint label={t('documents.staleUndeterminedHint')} focusable>
      <Badge
        size="sm"
        miw="fit-content"
        variant="transparent"
        c={fill.text}
        styles={{ root: { textTransform: 'none', letterSpacing: 'normal', fontWeight: 400, paddingInline: 0 } }}
        data-results-stale-undetermined="PartiallyHidden"
        /* ✎ 12.11 (U2, live pass W15r): without a sign the badge did not hint that it has an explanation — "Freshness
           unknown" remained a mystery. The "?" sign is only a hint indicator (aria-hidden): the explanation for the screen reader is given by Hint. */
        rightSection={
          <svg width={12} height={12} viewBox="0 0 24 24" aria-hidden="true" data-hint-affordance="" fill="none" stroke="currentColor" strokeWidth={2}>
            <circle cx={12} cy={12} r={9} />
            <path d="M9.5 9.5a2.5 2.5 0 1 1 3.5 2.3c-.6.3-1 .8-1 1.5v.7M12 17v.5" />
          </svg>
        }
      >
        {t('documents.staleUndetermined')}
      </Badge>
    </Hint>
  );
}
