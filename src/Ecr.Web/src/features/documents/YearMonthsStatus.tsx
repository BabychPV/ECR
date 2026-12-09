import { t } from '@/shared/i18n';

/**
 * ✎ doc-header-redesign: зведення «Submitted: January–June · Draft: …» у рядку стану замінила смужка місяців шапки
 * (`header/DocumentHeadParts.tsx`, стан — кольором і словом у `aria-label`); тут лишились тип і слово стану.
 */

/** Стан одного місяця річного аркуша (`submission-target.monthColumns`, злитий по місяцях). */
export interface MonthStatus {
  readonly periodKey: number;
  readonly status: string;
}

/** Слово стану (`status.sheet.*`, літеральні ключі для сторожа каталогу); невідомий стан — як є. */
export function stateWord(state: string): string {
  switch (state) {
    case 'Draft':
      return t('status.sheet.Draft');
    case 'Submitted':
      return t('status.sheet.Submitted');
    case 'Approved':
      return t('status.sheet.Approved');
    case 'Rejected':
      return t('status.sheet.Rejected');
    default:
      return state;
  }
}
