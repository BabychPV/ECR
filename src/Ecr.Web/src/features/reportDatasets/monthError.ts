import { t } from '@/shared/i18n';
import { isYearMonth } from './draftModel';

/** Error label for the month field yyyymm; undefined if the field is empty or valid. */
export function monthError(value: number | null): string | undefined {
  return value !== null && !isYearMonth(value) ? t('reportDatasets.sources.monthInvalid') : undefined;
}
