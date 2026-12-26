import type { CSSProperties } from 'react';

/**
 * C09: the width of the numbers before the names in a tree (`.ecr-tnav-no`), in characters of its monospace font: the longest number of the
 * WHOLE list, also of what is filtered out or closed, so that the names begin on one line and do not move. Given to the element of the tree.
 */
export function treeNumberWidth(numbers: Iterable<string>): CSSProperties {
  let longest = 1;
  for (const number of numbers) longest = Math.max(longest, number.length);

  return { '--ecr-tnav-no-ch': String(longest) } as CSSProperties;
}
