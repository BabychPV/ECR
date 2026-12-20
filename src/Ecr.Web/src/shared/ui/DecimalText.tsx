import type { JSX } from 'react';
import { Text, type TextProps } from '@mantine/core';
import { formatDecimalReadable, ReadableSignificantDigits, type DecimalGrouping } from '@/shared/format/number';
import './DecimalText.css';

export interface DecimalTextProps extends Omit<TextProps, 'children'> {
  /** A `decimal` string (or number); empty - `empty`. */
  readonly value: string | number | null | undefined;
  /** What to show when there is no value. */
  readonly empty?: string;
  /** Significant digits. */
  readonly significant?: number;
  /** Thousands grouping: in a column - the column's `columnGrouping(...)`, next to input fields - `'never'`. */
  readonly grouping?: DecimalGrouping;
}

/**
 * A decimal for reading in tables and cards (human 25.11): the same display as `DecimalInput` unfocused, the exact
 * value in the hint (`title`), tabular digits. A non-numeric value is shown as is.
 */
export function DecimalText({
  value,
  empty = '—',
  significant = ReadableSignificantDigits,
  grouping = 'min2',
  ...rest
}: DecimalTextProps): JSX.Element {
  if (value === null || value === undefined || value === '') {
    return (
      <Text span inherit {...rest}>
        {empty}
      </Text>
    );
  }
  const readable = formatDecimalReadable(value, significant, undefined, grouping);
  return (
    <Text
      span
      inherit
      {...rest}
      className="ecr-tabular"
      title={readable?.rounded === true ? readable.exact : undefined}
      data-rounded={readable?.rounded === true ? '' : undefined}
    >
      {readable?.text ?? String(value)}
    </Text>
  );
}
