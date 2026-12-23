import { notifications } from '@mantine/notifications';
import { t } from '@/shared/i18n';
import { notificationCloseButtonProps } from '@/shared/ui/notify';
import { readNumber } from './numberReading';

/**
 * ✎ fx-doc-workflow-ux AC-2 (tester A-07): input into a numeric cell is validated ON THE CLIENT before the PATCH.
 *
 * Previously "abc", "1.2.3", "=1+1", "1e400" and 20 digits went to the server (`coerce` leaves unrecognized text as text), the server gave
 * `422`, and the cell hung with a "Retry save" that could never succeed. Here - the same grammar as in paste/`coerce`
 * (`readNumber`), plus two boundary cases it does not know: a number magnitude beyond `double` and more than 15 significant digits
 * (precision the server will not keep).
 */

/** How many significant digits the input accepts (beyond that precision is lost - the server rejects). */
export const MaxSignificantDigits = 15;

export type NumericInputProblem = 'format' | 'ambiguous' | 'range' | 'digits';

/**
 * Why the text does not fit a numeric cell; `null` - it fits (including empty: that is "clear the cell").
 */
export function numericInputProblem(raw: string): NumericInputProblem | null {
  if (raw.trim().length === 0) return null;

  const reading = readNumber(raw);
  if (reading.kind === 'ambiguous') return 'ambiguous';
  if (reading.kind !== 'number') return 'format';

  // "1e400": the grammar passes, but the magnitude exceeds `double` - this is not "not a number", but "out of range".
  if (!Number.isFinite(Number(reading.text))) return 'range';

  const mantissa = reading.text.replace(/^[+-]/, '').replace(/[eE].*$/, '');
  const significant = mantissa.replace('.', '').replace(/^0+/, '').replace(/0+$/, '');
  if (significant.length > MaxSignificantDigits) return 'digits';

  return null;
}

/**
 * Column types where input is ALWAYS a number. Formula/Calculated are deliberately absent: a text formula accepts a text manual value
 * (e2e formulaOverrideLive "text formula takes a text manual value") - their input is validated by the server.
 */
export const NumericTypes: ReadonlySet<string> = new Set(['Decimal', 'Int']);

/** An explanation for the person: what is wrong with what was entered in column `column`. */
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
/** One id: repeated refusals REPLACE the message rather than stacking on top of the toolbar (coord. 07.12). */
export const NumericInputNoticeId = 'grid-number-input';

/** Shows the explanation of rejected input - the only message with a fixed id. */
export function showNumericProblem(problem: NumericInputProblem, column: string): void {
  notifications.hide(NumericInputNoticeId);
  notifications.show({
    id: NumericInputNoticeId,
    color: 'statusWarning',
    message: numericInputMessage(problem, column),
    closeButtonProps: notificationCloseButtonProps,
  });
}
