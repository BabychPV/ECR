import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** Retired registry fields that the calculations of a month (or of the unapproved months of a year) read. */
export type RetiredFieldReads = components['schemas']['RetiredFieldReadsDto'];

/** All answers of a document. The third part of the key is a word, so the prefix of a month does not reach them. */
export function retiredFieldReadsOf(documentId: number): readonly unknown[] {
  return ['document', documentId, 'retired-field-reads'];
}

/** An answer depends on the approval of the months: `refreshSheetWorkflow` invalidates all answers of the document. */
export function retiredFieldReadsKey(documentId: number, periodKey: number, year: boolean): readonly unknown[] {
  return [...retiredFieldReadsOf(documentId), periodKey, year];
}

export function getRetiredFieldReads(documentId: number, periodKey: number, year: boolean): Promise<RetiredFieldReads> {
  return apiFetch<RetiredFieldReads>(
    `/api/v1/documents/${String(documentId)}/retired-field-reads?periodKey=${String(periodKey)}${year ? '&year=true' : ''}`,
  );
}
