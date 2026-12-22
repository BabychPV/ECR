import type { JSX } from 'react';
import { Text } from '@mantine/core';
import { listPartText, type ListPart } from './listPart';

/** The line under a list that is a part; nothing when the list is whole. */
export function ListPartNote({
  part,
  narrow = false,
}: {
  readonly part: ListPart | null | undefined;
  /** The person can find the rest by typing in the same place. */
  readonly narrow?: boolean;
}): JSX.Element | null {
  const text = listPartText(part, narrow);
  if (text === null) return null;

  return (
    <Text size="xs" c="dimmed" role="note" data-list-part="">
      {text}
    </Text>
  );
}
