import type { JSX } from 'react';
import { TextInput, type TextInputProps } from '@mantine/core';

/**
 * Місяць у вигляді `ррррмм` (202601): лише цифри, щонайбільше шість; порожнє поле — `null` («межа відкрита»).
 *
 * ⚠ Не `NumberInput`: заради двох-трьох полів він додавав маршруту редактора ~8 КБ gzip і виводив його за бюджет
 * D-132. Чи число справді є місяцем (`isYearMonth`), перевіряє викликач — він же показує помилку.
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
