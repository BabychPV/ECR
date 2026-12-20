import { useState, type JSX } from 'react';
import { flushSync } from 'react-dom';
import { TextInput, type TextInputProps } from '@mantine/core';
import { expandExponentInput, formatDecimalReadable, ReadableSignificantDigits } from '@/shared/format/number';

/** Alignment and tabular digits - one rule for all numeric fields. */
const NumericInputStyles = { input: { textAlign: 'end' as const, fontVariantNumeric: 'tabular-nums' } };

export interface DecimalInputProps extends Omit<TextInputProps, 'value' | 'onChange' | 'inputMode'> {
  /** The stored `decimal` string (full precision) or what the user typed. */
  readonly value: string;
  /** New field text - as typed; parsing and normalization stay with the caller. */
  readonly onValueChange: (next: string) => void;
  /** Significant digits in the non-focused display. */
  readonly significant?: number;
}

/**
 * Decimal field (human 25.11, LIVE): unfocused - a readable display (`formatDecimalReadable`: no trailing
 * zeros, ≤ 7 significant digits, tiny ones - `4.013E-13`), the exact value in the hint; focused - the stored string IN FULL,
 * for editing. An unchanged value stays the same string (the display does not touch `value`), so no
 * rounded one goes to the server.
 *
 * ⚠ A non-numeric value (input error) is shown as is both focused and unfocused - so the error is visible.
 *
 * ✎ 25.11 (card number-format-consistent): in the input field thousands are NEVER grouped (`'never'`) and there is no exponent;
 * what was typed in exponent form (`1e-9`) is expanded on blur into the same decimal (`0.000000001`, decimal shift without `Number`) and
 * goes to the caller via `onValueChange` - the caller's parsing sees an ordinary number.
 */
export function DecimalInput({
  value,
  onValueChange,
  significant = ReadableSignificantDigits,
  label,
  'aria-label': ariaLabel,
  readOnly,
  onFocus,
  onBlur,
  title,
  ...rest
}: DecimalInputProps): JSX.Element {
  const [focused, setFocused] = useState(false);
  const readable = formatDecimalReadable(value, significant, undefined, 'never');
  const shown = focused || readable === null ? value : readable.text;
  const hint = readable?.rounded === true ? readable.exact : undefined;

  return (
    <TextInput
      {...rest}
      label={label}
      aria-label={ariaLabel}
      inputMode="decimal"
      value={shown}
      readOnly={readOnly}
      title={title ?? hint}
      data-rounded={!focused && hint !== undefined ? '' : undefined}
      styles={NumericInputStyles}
      onFocus={(event) => {
        // ⚠ The field text on focus CHANGES (display → full string): synchronously, and then select all - otherwise the caret
        // would sit at a random place of the other string, and what was typed would merge with it (e2e: «97.000…96.5»).
        const differs = readable !== null && readable.text !== value;
        flushSync(() => setFocused(true));
        if (differs && !readOnly) event.currentTarget.select();
        onFocus?.(event);
      }}
      onBlur={(event) => {
        setFocused(false);
        const expanded = expandExponentInput(event.currentTarget.value);
        if (!readOnly && expanded !== event.currentTarget.value) onValueChange(expanded);
        onBlur?.(event);
      }}
      onChange={(event) => onValueChange(event.currentTarget.value)}
    />
  );
}
