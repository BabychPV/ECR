import { t } from '@/shared/i18n';
import type { PublishedFieldUse } from './useHeaderUsage';

/**
 * The line under "Type" in the field inspector: how many permits have a value in the field. `null` - nothing is said:
 * the number is not known (still on its way, or the reader was not given it), and a guess would be worse than silence.
 */
export function headerTypeHint(dataType: string, use: PublishedFieldUse | undefined, permitCount: number): string | null {
  if (dataType === 'Bool') return t('permits.editor.header.values.flag');
  if (use === undefined) return t('permits.editor.header.values.none');
  if (use.permits === null) return null;
  const params = { count: use.permits, total: permitCount };
  if (permitCount <= 1) return use.permits === 0 ? t('permits.editor.header.values.none') : t('permits.editor.header.values.only');
  if (use.permits >= permitCount) return t('permits.editor.header.values.all', params);
  return use.permits === 1 ? t('permits.editor.header.values.one', params) : t('permits.editor.header.values.some', params);
}
