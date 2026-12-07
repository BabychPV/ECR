import { notifications } from '@mantine/notifications';
import { t } from '@/shared/i18n';
import { notificationCloseButtonProps } from '@/shared/ui/notify';
import { readNumber } from './clipboard';

/**
 * ✎ fx-doc-workflow-ux AC-2 (тестер A-07): введення в числову комірку перевіряється НА КЛІЄНТІ до PATCH.
 *
 * Раніше «abc», «1.2.3», «=1+1», «1e400» і 20 цифр їхали на сервер (`coerce` лишає нерозпізнане текстом), сервер давав
 * `422`, а комірка висіла з «Retry save», який ніколи не вдасться. Тут — та сама граматика, що й у вставці/`coerce`
 * (`readNumber`), плюс два межові випадки, яких вона не знає: порядок числа поза `double` і понад 15 значущих цифр
 * (точність, яку сервер не збереже).
 */

/** Скільки значущих цифр приймає введення (далі точність втрачається — сервер відхиляє). */
export const MaxSignificantDigits = 15;

export type NumericInputProblem = 'format' | 'ambiguous' | 'range' | 'digits';

/**
 * Чому текст не годиться для числової комірки; `null` — годиться (зокрема порожній: це «очистити комірку»).
 */
export function numericInputProblem(raw: string): NumericInputProblem | null {
  if (raw.trim().length === 0) return null;

  const reading = readNumber(raw);
  if (reading.kind === 'ambiguous') return 'ambiguous';
  if (reading.kind !== 'number') return 'format';

  // «1e400»: граматика проходить, але порядок виходить за `double` — це не «не число», а «поза діапазоном».
  if (!Number.isFinite(Number(reading.text))) return 'range';

  const mantissa = reading.text.replace(/^[+-]/, '').replace(/[eE].*$/, '');
  const significant = mantissa.replace('.', '').replace(/^0+/, '').replace(/0+$/, '');
  if (significant.length > MaxSignificantDigits) return 'digits';

  return null;
}

/**
 * Типи колонок, де ввід ЗАВЖДИ число. Formula/Calculated тут немає навмисно: текстова формула приймає текстове ручне значення
 * (e2e formulaOverrideLive «text formula takes a text manual value») — їхній ввід перевіряє сервер.
 */
export const NumericTypes: ReadonlySet<string> = new Set(['Decimal', 'Int']);

/** Пояснення людині: що не так із введеним у колонці column. */
export function numericInputMessage(problem: NumericInputProblem, column: string): string {
  switch (problem) {
    case 'ambiguous':
      return t('grid.numberInput.ambiguous', { column });
    case 'range':
      return t('grid.numberInput.range', { column });
    case 'digits':
      return t('grid.numberInput.digits', { column, max: MaxSignificantDigits });
    case 'format':
      return t('grid.numberInput.format', { column });
  }
}
/** Один id: повторні відмови ЗАМІНЮЮТЬ повідомлення, а не складаються стосом поверх тулбара (коорд. 07.12). */
export const NumericInputNoticeId = 'grid-number-input';

/** Показує пояснення відхиленого вводу — єдине повідомлення з фіксованим id. */
export function showNumericProblem(problem: NumericInputProblem, column: string): void {
  notifications.hide(NumericInputNoticeId);
  notifications.show({
    id: NumericInputNoticeId,
    color: 'statusWarning',
    message: numericInputMessage(problem, column),
    closeButtonProps: notificationCloseButtonProps,
  });
}
