import type { CSSProperties, JSX, ReactNode } from 'react';
import { Group, Input, type GroupProps } from '@mantine/core';
import './FieldRow.css';

/** A label as high as that of the neighbours, with nothing to read in it. */
const NoLabel = '\u00a0';

/** The height of a field, `xs` and `sm` alike, and of a `sm` button (`controls.css`); an `xs` button is lower than a field. */
const FieldHeight = 'var(--ecr-ctl-height)';

/**
 * C10: a row of fields and of what stands beside them (buttons, a checkbox, a badge). The fields stand on one line by their labels, so the
 * hint and the error under one of them only make the row longer and move nothing beside it. What has no label goes into `FieldRowActions`.
 */
export function FieldRow({ children, gap = 'xs', ...rest }: Omit<GroupProps, 'align'>): JSX.Element {
  return (
    <Group {...rest} gap={gap} align="flex-start">
      {children}
    </Group>
  );
}

/**
 * Fields side by side whose labels, hints or errors may take a different number of lines each (a long language, a narrow window): label by label,
 * hint by hint, input by input. All the fields have the same parts.
 */
export function AlignedFields({ columns, maw, children }: { readonly columns: number; readonly maw?: number; readonly children: ReactNode }): JSX.Element {
  return (
    <div className="ecr-aligned-fields" style={{ '--ecr-aligned-columns': columns, maxWidth: maw } as CSSProperties}>
      {children}
    </div>
  );
}

/** What stands beside the fields without a label of its own: exactly at the height of the field. `size` - that of the fields, for the height of the label; buttons are `sm`. */
export function FieldRowActions({ size = 'sm', children }: { readonly size?: 'xs' | 'sm'; readonly children: ReactNode }): JSX.Element {
  return (
    <Input.Wrapper size={size} label={NoLabel} labelElement="div" labelProps={{ 'aria-hidden': true }}>
      <Group gap="xs" wrap="wrap" mih={FieldHeight}>
        {children}
      </Group>
    </Input.Wrapper>
  );
}
