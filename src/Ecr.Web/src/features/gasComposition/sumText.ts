import { t } from '@/shared/i18n';
import { deviates, type GasSumCheck } from './api';

/** Up to six digits, without trailing zeros. */
export const rounded = (value: number): string => String(Math.round(value * 1e6) / 1e6);

/** Why Σ is not compared with 100 % and who can change it. */
export function sumNotCheckedText(check: GasSumCheck): string {
  return check.ruleCode === null
    ? t('gasComposition.sumNotChecked', { registry: check.registryCode })
    : t('gasComposition.sumBadTolerance', { registry: check.registryCode, rule: check.ruleCode });
}

/** What the comparison of Σ with 100 % says, what it means for the calculations and what to do next. */
export function sumText(sum: number, check: GasSumCheck | null): string {
  if (sum === 0) return t('gasComposition.editor.sumEmpty');
  if (check === null) return '';
  if (check.tolerance === null) return sumNotCheckedText(check);
  const tolerance = rounded(Number(check.tolerance));
  return deviates(sum, check)
    ? t('gasComposition.editor.sumOff', { diff: rounded(Math.abs(sum - 100)), tolerance, rule: check.ruleCode ?? '' })
    : t('gasComposition.editor.sumOk', { tolerance });
}
