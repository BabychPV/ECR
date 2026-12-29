import { createContext, useContext, type JSX, type ReactNode } from 'react';
import { Group, rem, type GroupProps, type MantineSize } from '@mantine/core';

/**
 * Structure of ONE filter row — shared by all filter panels of the app
 * (Documents, change log, "Consistency issues", tasks, UI strings,
 * source events, etc.).
 *
 * ⛔ Why a separate component, not `<Group align="end">` on each page.
 * A field with a label is taller than a checkbox, a switch and the "Clear filters" button
 * without a label. Aligned by the BOTTOM edge, they stand "on the floor" of the field, not
 * on its middle line: the checkbox and switch are shorter than the field, so their
 * text ended up lower than the text in the field (live stand, 2026-10-06: "Late edits
 * only", "Clear filters", "Unresolved only" — "not in line"). Each page
 * patched this its own way — `mb="xs"`, `mt="lg"`, `align="flex-start"` — and no
 * patch matched another.
 *
 * There is one rule here:
 *  1. the row is `align="flex-end"`: the bottom edges of fields are on one line, whatever
 *     label is above them;
 *  2. everything that is NOT a field with a label (checkbox, switch, reset button,
 *     counter, badge) goes into `<FilterInline>` — a box exactly the FIELD HEIGHT
 *     of this row with content centered. Then the checkbox's middle line coincides with
 *     the middle line of the text in the field at any font size.
 *
 * ⚠ There must be no visible `description` under a field in the row: it lowers
 * the bottom edge of that very field, and the row is pushed apart again. Explanations are under the row
 * (`FilterHints`), and in the field they are hidden from the eye (`readerOnlyDescription`).
 */

/** Field size of the row — `FilterInline` height depends on it. */
type FilterRowSize = Extract<MantineSize, 'xs' | 'sm' | 'md'>;

/**
 * Field height by size: `xs` and `sm` are the height of a control in the chosen density, as `controls.css` gives them to a field;
 * `md` is Mantine's own. ⛔ Mantine's 30 and 36 stood here, while the fields are 28: a button in the box stood 1-4 px higher (F292).
 *
 * ⚠ Not `var(--input-height-xs)`: this variable is defined only on the field itself, not on `:root`.
 */
const InputHeights: Readonly<Record<FilterRowSize, string>> = { xs: 'var(--ecr-ctl-height)', sm: 'var(--ecr-ctl-height)', md: rem(42) };

const FilterRowSizeContext = createContext<FilterRowSize>('xs');

export interface FilterRowProps extends Omit<GroupProps, 'align' | 'children'> {
  /** Field size of the row; default — `xs`, as in most panels. */
  readonly size?: FilterRowSize | undefined;

  readonly children?: ReactNode;
}

/** Filter row: fields, checkboxes, reset button — in one line. */
export function FilterRow({ size = 'xs', gap = 'xs', wrap = 'wrap', children, ...rest }: FilterRowProps): JSX.Element {
  return (
    <FilterRowSizeContext.Provider value={size}>
      <Group gap={gap} wrap={wrap} align="flex-end" data-filter-row={size} {...rest}>
        {children}
      </Group>
    </FilterRowSizeContext.Provider>
  );
}

/**
 * A row element without a label above it (checkbox, switch, button, counter):
 * the height of the row's field, content centered. With `wrap="wrap"` that is its least height: what doesn't fit takes a second line,
 * and the box grows with it (F367).
 */
export function FilterInline({
  children,
  gap = 'xs',
  wrap = 'nowrap',
  ...rest
}: Omit<GroupProps, 'h' | 'align'> & { readonly children?: ReactNode }): JSX.Element {
  const size = useContext(FilterRowSizeContext);

  return (
    <Group {...(wrap === 'nowrap' ? { h: InputHeights[size] } : { mih: InputHeights[size] })} gap={gap} wrap={wrap} align="center" data-filter-inline="" {...rest}>
      {children}
    </Group>
  );
}
