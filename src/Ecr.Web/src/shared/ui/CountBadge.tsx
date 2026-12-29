import type { ComponentPropsWithoutRef, JSX } from 'react';
import { Badge, type BadgeProps } from '@mantine/core';

type CountBadgeProps = Omit<BadgeProps, 'circle' | 'miw' | 'children'> &
  Omit<ComponentPropsWithoutRef<'div'>, keyof BadgeProps | 'children'> & {
    /** What is drawn: a number, or "50+". */
    readonly count: number | string;
  };

/**
 * Counter on a button, a tab or a menu item (F358): a circle for one character, a pill as wide as its text for more. A Mantine circle has
 * a fixed width, so "15" was cut to "1..".
 */
export function CountBadge({ count, ...rest }: CountBadgeProps): JSX.Element {
  const text = String(count);

  return (
    <Badge {...rest} circle={text.length === 1} {...(text.length === 1 ? {} : { miw: 'max-content' })} data-count-badge="">
      {text}
    </Badge>
  );
}
