import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** Retired registry fields that the calculations of a month (or of the unapproved months of a year) read. */
export type RetiredFieldReads = components['schemas']['RetiredFieldReadsDto'];

/** Under the document prefix: a return to work or a recalculation invalidates it with the rest of the document. */
export function retiredFieldReadsKey(documentId: number, periodKey: number, year: boolean): readonly unknown[] {
  return ['document', documentId, 'retired-field-reads', periodKey, year];
}

export function getRetiredFieldReads(documentId: number, periodKey: number, year: boolean): Promise<RetiredFieldReads> {
  return apiFetch<RetiredFieldReads>(
    `/api/v1/documents/${String(documentId)}/retired-field-reads?periodKey=${String(periodKey)}${year ? '&year=true' : ''}`,
  );
}
