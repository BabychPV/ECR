import type { JSX } from 'react';
import { TextInput, type TextInputProps } from '@mantine/core';

/**
 * A month as `yyyymm` (202601): digits only, at most six; an empty field — `null` («the bound is open»).
 *
 * ⚠ Not `NumberInput`: for the sake of two or three fields it added ~8 KB gzip to the editor route and took it over the
 * D-132 budget. Whether the number really is a month (`isYearMonth`) is checked by the caller — it also shows the error.
 */
export function YearMonthInput({
  value,
  onChange,
  label,
  'aria-label': ariaLabel,
  ...rest
}: Omit<TextInputProps, 'value' | 'onChange' | 'inputMode' | 'maxLength'> & {
  readonly value: number | null | undefined;
  readonly onChange: (next: number | null) => void;
}): JSX.Element {
  return (
    <TextInput
      {...rest}
      label={label}
      aria-label={ariaLabel}
      inputMode="numeric"
      maxLength={6}
      value={value === null || value === undefined ? '' : String(value)}
      onChange={(event) => {
        const digits = event.currentTarget.value.replace(/\D/g, '').slice(0, 6);
        onChange(digits.length === 0 ? null : Number(digits));
      }}
    />
  );
}
