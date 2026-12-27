import { createContext, useCallback, useContext } from 'react';
import { formatPeriodKey } from '@/shared/format/periodKey';

/**
 * The days of a period that is not a month. The key of a period is its number in the year (`202602` is February or the second quarter), so its days
 * come from the calendar of the project.
 */
export interface DocumentPeriod {
  readonly periodKey: number;
  /** `PeriodKind` of the project: `Quarterly`, `Yearly` or `Custom`. */
  readonly kind: string;
  /** First and last day, `yyyy-MM-dd`; `null` - the calendar has not come (yet), the days are not known. */
  readonly start: string | null;
  readonly end: string | null;
}

/** The period the document page shows; `null` - it is a month, its days follow from the key. */
export const DocumentPeriodContext = createContext<DocumentPeriod | null>(null);

/** Name of a period by its key. */
export type PeriodName = (periodKey: number) => string;

/** Name of a period in a project of this `PeriodKind`; without a kind - a month. A key that is no period stays as it is. */
export function periodNameOf(periodKey: number, kind?: string | null): string {
  return formatPeriodKey(periodKey, kind ?? undefined) || String(periodKey);
}

/** Names of the periods of the document on the page: 202602 is "Q2 2026" in a project of quarters, else "February 2026". */
export function usePeriodName(): PeriodName {
  const kind = useContext(DocumentPeriodContext)?.kind;

  return useCallback((periodKey) => periodNameOf(periodKey, kind), [kind]);
}

/** The days of `periodKey` when it is not a month; `null` - a month, or another period than the page shows. */
export function useDocumentPeriod(periodKey: number): DocumentPeriod | null {
  const period = useContext(DocumentPeriodContext);

  return period?.periodKey === periodKey ? period : null;
}
