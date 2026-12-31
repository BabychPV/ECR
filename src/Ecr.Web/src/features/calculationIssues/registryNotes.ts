import { t } from '@/shared/i18n';

/** What a calculation told about a number it gave all the same (`RegistryNote` of the server); an unknown one is named as it came. */
export function registryNoteText(note: string): string {
  switch (note) {
    case 'Draft':
      return t('calculation.registryNote.draft');
    case 'Ended':
      return t('calculation.registryNote.ended');
    case 'NotYet':
      return t('calculation.registryNote.notYet');
    case 'PartOfMonth':
      return t('calculation.registryNote.partOfMonth');
    case 'NotChosen':
      return t('calculation.registryNote.notChosen');
    case 'NoRow':
      return t('calculation.registryNote.noRow');
    case 'Unclear':
      return t('calculation.registryNote.unclear');
    case 'HistoryNotRead':
      return t('calculation.registryNote.historyNotRead');
    case 'NoTable':
      return t('calculation.registryNote.noTable');
    case 'RowsOff':
      return t('calculation.registryNote.rowsOff');
    default:
      return note;
  }
}
