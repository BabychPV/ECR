import { DefaultLanguage, language, t } from '@/shared/i18n';
import type { PermitTypeColumn, PermitTypeTable } from '../api/types';
import { ListScopes } from './draftModel';

/*
 * Type editor labels (Permits, PM-08b). Names in the contract are `{ en, ru, kz }`, not the catalog `LocalizedText`,
 * so `localized()` does not fit here.
 */

/** Text in the user language → in the default language → the first available → empty. */
export function textOf(text: Readonly<Record<string, string>> | null | undefined, lang: string = language()): string {
  if (text === null || text === undefined) return '';
  const exact = text[lang];
  if (exact !== undefined && exact.trim() !== '') return exact;
  const fallback = text[DefaultLanguage];
  if (fallback !== undefined && fallback.trim() !== '') return fallback;
  return Object.values(text).find((value) => value.trim() !== '') ?? '';
}

/** Second label under the header: a language other than the main one (mockup: the Russian name under the English). */
export function secondaryTextOf(text: Readonly<Record<string, string>>, primary: string): string {
  const order = ['ru', 'en', 'kz'];
  for (const lang of order) {
    const value = text[lang];
    if (value !== undefined && value.trim() !== '' && value !== primary) return value;
  }
  return '';
}

/** Column data type label for the table: "Link → Substances", "Choice", "Number". */
export function columnTypeLabel(column: PermitTypeColumn, tables: readonly PermitTypeTable[]): string {
  if (column.dataType === 'Lookup') {
    switch (column.listScope) {
      case ListScopes.shared:
        return t('permits.editor.type.linkRegistry', { name: column.listRegistryCode ?? '' });
      case ListScopes.type:
        return t('permits.editor.type.choice');
      case ListScopes.permit: {
        const sibling = tables.find((table) => table.code.toLowerCase() === (column.siblingTableCode ?? '').toLowerCase());
        return t('permits.editor.type.linkTable', { name: sibling === undefined ? (column.siblingTableCode ?? '') : textOf(sibling.nameL10n) });
      }
      default:
        return t('permits.editor.type.Lookup');
    }
  }
  return dataTypeLabel(column.dataType);
}

/** Data type label without the list scope. An unknown type is shown as is. */
export function dataTypeLabel(dataType: string): string {
  switch (dataType) {
    case 'String':
      return t('permits.editor.type.String');
    case 'Int':
      return t('permits.editor.type.Int');
    case 'Decimal':
      return t('permits.editor.type.Decimal');
    case 'Bool':
      return t('permits.editor.type.Bool');
    case 'Date':
      return t('permits.editor.type.Date');
    case 'Lookup':
      return t('permits.editor.type.Lookup');
    default:
      return dataType;
  }
}

/** Registry code of the table — as the server composes it (`PRM_<type>_<table>`). */
export function tableRegistryCode(typeCode: string, tableCode: string): string {
  return `PRM_${typeCode}_${tableCode}`;
}

/** Registry code of the type header. */
export function headerRegistryCode(typeCode: string): string {
  return `PRM_${typeCode}`;
}
