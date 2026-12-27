import { createContext, useContext } from 'react';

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

/** The days of `periodKey` when it is not a month; `null` - a month, or another period than the page shows. */
export function useDocumentPeriod(periodKey: number): DocumentPeriod | null {
  const period = useContext(DocumentPeriodContext);

  return period?.periodKey === periodKey ? period : null;
}
