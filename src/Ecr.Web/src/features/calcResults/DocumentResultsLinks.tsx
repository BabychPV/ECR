import type { JSX } from 'react';
import { Link } from 'react-router-dom';
import { Badge, Button, Group } from '@mantine/core';
import { t } from '@/shared/i18n';

/** URL of the document's "Calculation results" overview for a year (with the annual layout's "result month"). */
export function resultsHref(documentId: number, periodKey: number, yearLayout: boolean): string {
  const year = Math.floor(periodKey / 100);
  const month = periodKey % 100;
  return `/documents/${String(documentId)}/results?year=${String(year)}${yearLayout ? `&month=${String(month)}` : ''}`;
}

/**
 * "All months" in the document table's band (both layouts, CALC-RESULTS.md §2): all calculated numbers of the document for the
 * year. ⚠ Only for `Calculation.View` — the same right protects `GET …/calculation-results/year`.
 */
export function AllMonthsLink({
  documentId,
  periodKey,
  yearLayout,
}: {
  readonly documentId: number;
  readonly periodKey: number;
  readonly yearLayout: boolean;
}): JSX.Element {
  return (
    <Button
      component={Link}
      to={resultsHref(documentId, periodKey, yearLayout)}
      variant="subtle"
      size="xs"
      title={t('calcResults.allMonthsHint', { year: Math.floor(periodKey / 100) })}
      data-testid="doc-cr-all"
    >
      {t('calcResults.allMonths')}
    </Button>
  );
}

/**
 * Annual layout (D-474, mockup variant A): instead of the month switcher — "Year YYYY".
 *
 * ✎ LAND-YEAR L7a: the "Calculated: <month>" menu was removed — it changed `?periodKey`, i.e. it was the same
 * month switcher. After L1/L2b the calculated month columns show the owner month's numbers (formulas — cells of the
 * month instance, methodologies — `CalculatedCellOverlay` by owner) for any viewing period, and the page
 * itself leads any month to the year anchor (`yearAnchorOf`). All result months — "All months" (`AllMonthsLink`).
 */
export function YearLayoutChips({ periodKey }: { readonly periodKey: number }): JSX.Element {
  const year = Math.floor(periodKey / 100);
  return (
    <Group gap="xs" wrap="nowrap">
      <Badge variant="light" color="gray" data-testid="doc-cr-year" title={t('calcResults.yearChipHint')}>
        {t('calcResults.yearChip', { year })}
      </Badge>
    </Group>
  );
}
