import { formatDate } from '@/shared/format/datetime';
import { formatDecimal } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import type { FurtherField } from './furtherModel';

/** The value of a header field as it is read (not edited). */
export function furtherText(field: FurtherField): string {
  const value = field.value ?? '';
  switch (field.dataType) {
    case 'Bool':
      if (value === '') return '';
      return value === 'true' ? t('permits.table.yes') : t('permits.table.no');
    case 'Date':
      return value === '' ? '' : formatDate(value);
    case 'Int':
    case 'Decimal':
      return formatDecimal(value) ?? value;
    default:
      return value;
  }
}
