import { formatDate } from '@/shared/format';
import { t } from '@/shared/i18n';
import type { StandIn } from './api';

/** The most chosen documents of one entry; more - all documents (the server refuses with the same number). */
export const MaxStandInDocuments = 100;

/** An entry that works now or will: it can be changed and ended. */
export function isOpen(entry: Pick<StandIn, 'state'>): boolean {
  return entry.state === 'Planned' || entry.state === 'OnNow';
}

export function standInDay(day: string): string {
  return formatDate(day);
}

/** The day before, for "choose a last day before": days are plain dates without a time zone. */
export function dayBefore(day: string): string {
  const date = new Date(`${day}T00:00:00Z`);
  date.setUTCDate(date.getUTCDate() - 1);

  return date.toISOString().slice(0, 10);
}

export function documentsText(entry: Pick<StandIn, 'allDocuments' | 'documents' | 'ownerDocumentCount'>): string {
  if (entry.allDocuments) return t('standIn.documents.allCount', { n: entry.ownerDocumentCount ?? '' });

  // Who works only in the chosen documents does not get the number of all.
  return entry.ownerDocumentCount === null
    ? t('standIn.documents.chosenCount', { n: entry.documents.length })
    : t('standIn.documents.someCount', { n: entry.documents.length, total: entry.ownerDocumentCount });
}

/** Every key is written out, so that the guard of the catalogue sees it. */
export function stateText(entry: Pick<StandIn, 'state' | 'endedAt'>): string {
  switch (entry.state) {
    case 'Planned':
      return t('standIn.state.planned');
    case 'OnNow':
      return t('standIn.state.onNow');
    case 'EndedEarly':
      return t('standIn.state.endedEarly', { day: entry.endedAt === null ? '' : formatDate(entry.endedAt) });
    case 'Cancelled':
      return t('standIn.state.cancelled');
    default:
      return t('standIn.state.ended');
  }
}

/** What the person may do, for the banner of a document and for "My tasks". */
export function rightsText(mayApprove: boolean): string {
  return mayApprove ? t('standIn.rights.approve') : t('standIn.rights.fill');
}

export interface Terms {
  readonly firstDay: string;
  readonly lastDay: string;
  /** `null` - all documents of the owner. */
  readonly documentIds: readonly number[] | null;
}

/** Another entry of the same owner that takes one of these documents on one of these days; the server asks the same. */
export function overlapping(entries: readonly StandIn[], owner: { projectId: number; ownerUserId: number }, terms: Terms, exceptId: number | null): StandIn | null {
  return (
    entries.find(
      (entry) =>
        isOpen(entry) &&
        entry.id !== exceptId &&
        entry.projectId === owner.projectId &&
        entry.ownerUserId === owner.ownerUserId &&
        entry.firstDay <= terms.lastDay &&
        entry.lastDay >= terms.firstDay &&
        (entry.allDocuments || terms.documentIds === null || entry.documents.some((d) => terms.documentIds?.includes(d.id) === true)),
    ) ?? null
  );
}
