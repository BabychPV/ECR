import type { Query } from '@tanstack/react-query';

/**
 * Query key for the document's methodology numbers for a period.
 *
 * ⚠ One expression for the panel and for those who invalidate it (recalculation of the affected ones in RT-25): diverging
 * keys gave "the panel did not update after recalculation" without any error.
 */
export function calculationResultsKey(documentId: number, periodKey: number): readonly unknown[] {
  return ['document', documentId, periodKey, 'calculation-results'];
}

/** Queries of methodology numbers for all documents and periods - for `invalidateQueries({ predicate })`. */
export function isCalculationResultsQuery(query: Pick<Query, 'queryKey'>): boolean {
  const key = query.queryKey;
  return key[0] === 'document' && key[3] === 'calculation-results';
}

/** Identifier of the "Recalculate" toast after an import: one per type, removed when the numbers are fresh. */
export const RecalculateHintId = 'import-recalculate-hint';
