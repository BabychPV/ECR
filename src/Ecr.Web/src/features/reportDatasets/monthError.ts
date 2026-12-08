import { t } from '@/shared/i18n';
import { isYearMonth } from './draftModel';

/** Підпис помилки для поля місяця yyyymm; undefined, якщо поле порожнє чи коректне. */
export function monthError(value: number | null): string | undefined {
  return value !== null && !isYearMonth(value) ? t('reportDatasets.sources.monthInvalid') : undefined;
}
