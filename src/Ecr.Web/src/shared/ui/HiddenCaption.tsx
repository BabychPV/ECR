import type { JSX } from 'react';
import { VisuallyHidden } from '@mantine/core';

/**
 * The name of a table that only a screen reader needs. The caption is the containing block of its text: otherwise in a table that scrolls the
 * text would belong to the page and could make the page longer.
 */
export function HiddenCaption({ children }: { readonly children: string }): JSX.Element {
  return (
    <caption style={{ position: 'relative' }}>
      <VisuallyHidden>{children}</VisuallyHidden>
    </caption>
  );
}
