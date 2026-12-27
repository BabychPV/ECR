import { formatDecimal } from '@/shared/format';
import { t } from '@/shared/i18n';

/** The numbers a unit can carry, in words; `null` - it has no limits. */
export function unitLimitsText(min: string | null, max: string | null): string | null {
  const shown = (value: string): string => formatDecimal(value) ?? value;

  if (min !== null && max !== null) return `${shown(min)} – ${shown(max)}`;
  if (min !== null) return t('units.limitsFrom', { min: shown(min) });
  if (max !== null) return t('units.limitsTo', { max: shown(max) });
  return null;
}
