import { t } from '@/shared/i18n';

/*
 * ⚠ A separate module from `ExportButton.tsx` (`D-132`): the «More» menu items of the document page need
 * only the formats and labels, while the button itself (export job, polling, toast) is loaded with the first
 * export start. `ExportButton.tsx` re-exports both.
 */

/**
 * Export format (ФВ-4.2). The same three values the server accepts
 * (`POST …/export` body `ExportRequest.format`); there is no fourth and nothing to add
 * it from — the list of valid values is defined by the SERVER (422
 * `err.ECR-REQ-0422.exportFormatUnknown` for anything else), so the client does not
 * duplicate this check — it only does not allow choosing anything outside these three.
 */
export type ExportFormat = 'xlsx' | 'csv' | 'json';

/**
 * Format switch labels — the values themselves, not a translation of labels, are taken
 * from the catalogue (`t()`), so as not to introduce a fourth literal in the UI next to the three
 * allowed contract values.
 */
export function exportFormatOptions(): { value: ExportFormat; label: string }[] {
  return [
    { value: 'xlsx', label: t('document.exportFormatXlsx') },
    { value: 'csv', label: t('document.exportFormatCsv') },
    { value: 'json', label: t('document.exportFormatJson') },
  ];
}
