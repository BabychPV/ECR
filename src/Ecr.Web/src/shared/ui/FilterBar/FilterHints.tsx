import type { CSSProperties, JSX } from 'react';
import { Stack, Text } from '@mantine/core';

/**
 * Explanations for the filter row fields — UNDER the row, not under the field label (`U-21`).
 *
 * ⛔ Why not a visible `description` in the fields themselves. The row is aligned `align="end"`,
 * and a field with an explanation under the label is taller than a field without one: in the cell log
 * two fields of four had explanations, two did not, so the labels stood on two
 * levels, and the row read as shifted. Adding explanations to all would mean
 * inventing texts that have nothing to say ("Origin" needs no explanation), and
 * adding new keys to `09-seed.sql`; moving the explanation under the field would push
 * the fields themselves apart. So the VISIBLE structure of all fields is identical — "label + field", and
 * the visible explanation text lives here.
 *
 * ⛔ Why `description` still REMAINS in the field, merely hidden from the eye.
 * The first attempt — its own `aria-describedby` on the field — silently did not work:
 * Mantine (`Input.mjs`) spreads its own `aria-describedby` AFTER the caller's
 * props, and it equals `undefined` when there is no `description`/`error`.
 * That is, the explanation vanished for the screen reader without any error. `description` is
 * the only way by which Mantine itself links an explanation to a field.
 *
 * ⚠ That is why this block is `aria-hidden`: the screen reader already gets the same text through
 * the field, and without this would read it twice. Both texts come from one catalog
 * key, so they have no way to diverge.
 *
 * ⚠ `c="dimmed"` is a theme token, not a hardcoded color: it reads equally well in both
 * themes (gates `a11y (dark)`/`a11y (light)`).
 */
export function FilterHints({
  texts,
  active,
}: {
  readonly texts: readonly string[];
  /**
   * An explanation that RIGHT NOW explains why what is typed in the field is not applied to
   * the query. It is emphasized (normal color and weight instead of `dimmed`),
   * but not in red: it is not the person's error, but a hint about what is missing.
   */
  readonly active?: string | null;
}): JSX.Element | null {
  if (texts.length === 0) return null;

  return (
    <Stack gap="xs" mb="md" aria-hidden="true" data-filter-hints="true">
      {texts.map((text) =>
        text === active ? (
          <Text key={text} size="xs" fw={600} data-filter-hint-active="true">
            {text}
          </Text>
        ) : (
          <Text key={text} size="xs" c="dimmed">
            {text}
          </Text>
        ),
      )}
    </Stack>
  );
}

/**
 * A style that hides the field's `description` from the eye but not from the screen reader.
 *
 * ⚠ The same technique as Mantine's `VisuallyHidden`: the element is out of flow, so
 * it adds no height above the field — and that height is what shifted the labels.
 * Passed as `styles={readerOnlyDescription}`.
 */
const visuallyHidden: CSSProperties = {
  position: 'absolute',
  width: 1,
  height: 1,
  margin: -1,
  padding: 0,
  border: 0,
  overflow: 'hidden',
  clip: 'rect(0 0 0 0)',
  whiteSpace: 'nowrap',
};

// ⚠ Mantine keeps a margin between the field and its description also when the description takes no place: that field stood higher (F292).
export const readerOnlyDescription = { description: visuallyHidden, wrapper: { marginBlock: 0 } } as const;
