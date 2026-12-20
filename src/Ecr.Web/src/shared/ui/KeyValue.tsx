import type { JSX, ReactNode } from 'react';
import { Box, Stack, Text } from '@mantine/core';
import { hasContent } from './TwoLine';

/**
 * A «label → value» list (`KIT.md` §6.7 `KeyValue`, step `UI-04`
 * of directive №15).
 *
 * ⚠ The markup is a real `<dl>`, not a grid of `<div>`s. A screen reader announces
 * a definition list as «list, 6 items» and allows jumping between them;
 * a set of identical `<div>`s it reads as continuous text in which the label does not
 * differ from the value. The details drawer (`KIT.md` §3) consists
 * of exactly such lists, so the cost of a mistake here is every second screen.
 */

/**
 * Reset of the BROWSER's own margins for `<dl>`/`<dd>`.
 *
 * ⛔ This is not a choice of margin but removal of someone else's: `dd` by default has
 * `margin-inline-start: 40px`, `dl` - `margin-block: 1em`. Without the reset
 * the value in the drawer would shift 40 pixels to the right of its label, and
 * the spacing between pairs would be set SIMULTANEOUSLY by the scale (`gap`) and the browser - i.e.
 * two sources, of which only one lives in the tokens.
 *
 * ⚠ That is why this is not a violation of `FV-14.11` either: the theme scale has no zero (it
 * starts at `xs` = 4px) and cannot, so a token cannot express this -
 * exactly the case that the comment on the rule itself calls allowed
 * («`height: '70vh'` … are not set by tokens and are not supposed to be»).
 */
const NoBrowserMargin = { marginBlockStart: 0, marginBlockEnd: 0 } as const;
const NoBrowserIndent = { ...NoBrowserMargin, marginInlineStart: 0 } as const;

/** Label and value on one row - the same as `Group gap="sm" align="baseline" wrap="nowrap"` gave. */
const WideRow = {
  display: 'grid',
  gridTemplateColumns: 'auto minmax(0, 1fr)',
  alignItems: 'baseline',
  columnGap: 'var(--mantine-spacing-sm)',
} as const;

export interface KeyValueItem {
  /** Label. */
  readonly label: string;

  /** Value: text, a number or a ready node (e.g. `StatusBadge`). */
  readonly value: ReactNode;

  /** Monospaced value - code, identifier, cell address. */
  readonly mono?: boolean | undefined;

  /** A small clarification under the value. */
  readonly hint?: string | undefined;
}

interface KeyValueProps {
  readonly items: readonly KeyValueItem[];

  /** Label and value on one row - for narrow drawers with short values. */
  readonly wide?: boolean | undefined;
}

/**
 * A list of pairs.
 *
 * ⛔ A pair without a value is **not drawn** (`D15-06`): no dash, no empty
 * `<dd>`. The reason is the same as in the directive: «`0 remarks` for an unchecked
 * document is the same lie as `A7-28`». A dash in a drawer reads as
 * «the server answered, and it is empty there», whereas in fact the field may be absent from
 * the response entirely - and the screen is obliged to show exactly this difference
 * by the absence of the row.
 *
 * ⛔ If there is no value in ANY pair - the component returns `null`, not
 * an empty `<dl>`. A screen reader announces an empty definition list («list, 0
 * items»), i.e. the ghost stays audible even when it is not visible.
 */
export function KeyValue({ items, wide = false }: KeyValueProps): JSX.Element | null {
  const visible = items.filter((item) => hasContent(item.value));

  if (visible.length === 0) return null;

  return (
    <Stack component="dl" gap={wide ? 'xs' : 'sm'} style={NoBrowserMargin} data-key-value="">
      {visible.map((item) => {
        const label = (
          <Text component="dt" size="xs" c="dimmed">
            {item.label}
          </Text>
        );

        const value = (
          <Text
            component="dd"
            size="sm"
            style={NoBrowserIndent}
            {...(item.mono === true ? { ff: 'monospace' as const } : {})}
          >
            {item.value}
          </Text>
        );

        /*
         * ⛔ The pair wrapper is a `div` DIRECTLY in `<dl>` and contains only `dt`/`dd`
         * (HTML allows exactly this). The wide variant used to put the pair in a
         * `Group` as well (`div` in `div`), and the clarification in a `<p>`: axe `definition-list`
         * and `dlitem` (serious, live run batch-2-a, defect 4). Now «on one
         * row» is done by the grid of the wrapper itself, and the clarification is one more `dd`.
         */
        return (
          <Box key={item.label} data-key-value-item="" style={wide ? WideRow : undefined}>
            {label}
            {value}

            {/* ⚠ The clarification is shown only together with the value: a hint for
                something that is not there is the same stub (`D15-06`). */}
            {item.hint !== undefined && item.hint.trim().length > 0 && (
              <Text
                component="dd"
                size="xs"
                c="dimmed"
                style={wide ? { ...NoBrowserIndent, gridColumn: '1 / -1' } : NoBrowserIndent}
                data-key-value-hint=""
              >
                {item.hint}
              </Text>
            )}
          </Box>
        );
      })}
    </Stack>
  );
}
