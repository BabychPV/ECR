import type { JSX, ReactNode } from 'react';
import { Box, Text } from '@mantine/core';

/**
 * Two lines in one cell: a human-readable label and the code beneath it
 * (`KIT.md` §6.4 `twoLine`, step `UI-04` of directive No. 15).
 *
 * ⚠ Why this is a separate component rather than a `<div>` with two `<Text>`: the rule
 * `KIT.md` §1.7 — "human labels instead of codes, code muted on the second
 * line" — applies to every list table, and there are twelve such screens.
 * Twelve custom `<div>`s would drift into twelve different sizes of
 * muted text, and bringing them back costs more than creating a single
 * place (the same reason as in `FV-14.11` for color).
 */

/**
 * Whether the value has anything to show (`D15-06`).
 *
 * ⛔ `D15-06` verbatim: "An element with no data **is not rendered** (no
 * placeholder, no fake number)". So an empty value is not "—" and not
 * an empty ghost node: the line is simply absent from the markup. A dash is
 * also a placeholder, just a short one: it takes up space, is read by a screen reader, and
 * is indistinguishable from "really empty" in the data.
 *
 * ⚠ `0` and `false` are DATA, not emptiness: `0 remarks` is a meaningful
 * answer. Only `null`, `undefined`, an empty or
 * whitespace-only string, and an empty node array count as empty.
 *
 * ⚠ The predicate lives here, not in a separate file: `TwoLine` is a single-line
 * primitive, and `KeyValue` is composed of exactly such lines and imports it
 * from here. Card `UI-04` does not provide for creating a fifth file for a three-character
 * function.
 */
export function hasContent(value: ReactNode): boolean {
  if (value === null || value === undefined || value === false) return false;
  if (typeof value === 'string') return value.trim().length > 0;
  if (Array.isArray(value)) return value.some((item: ReactNode) => hasContent(item));

  return true;
}

interface TwoLineProps {
  /** Top line — the human-readable label. */
  readonly primary?: ReactNode;

  /** Bottom line — code or clarification, muted. */
  readonly secondary?: ReactNode;

  /** Monospaced bottom line (code, cell address). */
  readonly mono?: boolean | undefined;

  /** Hover hint — usually the full text that does not fit. */
  readonly title?: string | undefined;
}

/**
 * Label and the code beneath it.
 *
 * ⛔ An empty line is not rendered at all (`D15-06`, see `hasContent`): if
 * there is no code, only the label remains with no empty space under it; if there is
 * nothing at all, the component returns `null`, not an empty `<div>`. An empty node
 * in a table is not neutral: it stretches the row and leaves a screen reader
 * a meaningless stop.
 */
export function TwoLine({ primary, secondary, mono = false, title }: TwoLineProps): JSX.Element | null {
  const showPrimary = hasContent(primary);
  const showSecondary = hasContent(secondary);

  if (!showPrimary && !showSecondary) return null;

  return (
    <Box title={title} data-two-line="">
      {showPrimary && (
        <Text size="sm" data-two-line-primary="">
          {primary}
        </Text>
      )}
      {showSecondary && (
        <Text
          size="xs"
          c="dimmed"
          data-two-line-secondary=""
          {...(mono ? { ff: 'monospace' as const } : {})}
        >
          {secondary}
        </Text>
      )}
    </Box>
  );
}
