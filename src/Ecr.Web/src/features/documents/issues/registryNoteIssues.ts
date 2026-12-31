import type { DocumentTableDto } from '@/api/types';
import type { CalculationIssues } from '@/features/calculationIssues/api';
import type { components } from '@/api/schema';
import { registryNoteText } from '@/features/calculationIssues/registryNotes';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { periodNameOf, type PeriodName } from '../documentPeriod';
import { copyFieldsOf, sheetTabKey } from '../sheetCopies/sheetCopyTypes';
import type { IssueItem } from './documentIssuesModel';

export type RegistryNote = components['schemas']['RegistryNoteDto'];

/** The notes of the answers for the originals and the sheet copies: the same one once. */
export function distinctNotes(answers: readonly (CalculationIssues | null | undefined)[]): RegistryNote[] {
  const all = answers.flatMap((data) => (Array.isArray(data?.notes) ? data.notes : []));
  return [...new Map(all.map((note) => [[note.periodKey, note.note, note.tableCode, note.sheetCopyId].join('|'), note])).values()];
}

/**
 * F400: one entry of Issues for each note, with the tables and months it is about. Shown and not counted: the number was given, and it may be right.
 * A table the page does not have is not named.
 */
export function registryNoteIssues(
  found: readonly RegistryNote[],
  tables: readonly DocumentTableDto[],
  yearLayout: boolean,
  periodName: PeriodName = periodNameOf,
): readonly IssueItem[] {
  const tableOf = (note: RegistryNote): DocumentTableDto | undefined =>
    tables.find((table) => table.tableCode === note.tableCode && (table.sheetCopyId ?? null) === (note.sheetCopyId ?? null));
  const groups = new Map<string, { note: RegistryNote; table: DocumentTableDto }[]>();
  for (const note of found) {
    const table = tableOf(note);
    if (table !== undefined) groups.set(note.note, [...(groups.get(note.note) ?? []), { note, table }]);
  }

  return [...groups].map(([kind, places]): IssueItem => {
    const periods = [...new Set(places.map((place) => place.note.periodKey))].sort((a, b) => a - b);
    const names = [...new Set(places.map(({ table }) => localized(table.tableNameL10n) || table.tableCode))];

    return {
      id: `registry-note:${kind}`,
      sheetKey: null,
      sheetName: '',
      sheetKeys: [...new Set(places.map(({ table }) => sheetTabKey(table.sheetCode, copyFieldsOf(table).sheetCopyId)))],
      kind: 'source',
      severity: 'warning',
      problem: registryNoteText(kind),
      where: [...names, ...(yearLayout ? [periods.map((period) => periodName(period)).join(', ')] : [])].join(' · '),
      why: t(kind === 'NoTable' ? 'inspector.issues.registryNote.noTableWhy' : 'inspector.issues.registryNote.why'),
      count: places.reduce((sum, place) => sum + place.note.rows, 0),
      unit: 'rows',
      atLeast: false,
      entries: [],
      target: null,
      targetLabel: 'goTo',
      secondary: null,
      details: [],
      calcMonths: [],
      technical: [],
      causeKind: null,
      tableDefId: null,
      periods: yearLayout ? periods : [],
      focusKeys: [],
      order: 0,
    };
  });
}
