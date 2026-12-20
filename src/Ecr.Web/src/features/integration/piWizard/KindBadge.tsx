import type { JSX } from 'react';
import { Badge } from '@mantine/core';
import { catalogKindHint, catalogKindLabel, type CatalogKind } from '@/features/mapping/piafCatalogApi';
import { Hint } from '@/shared/ui/Hint';

/**
 * PI object kind badge (layout 11.12: event — purple, element — blue). Colours — the theme palette with the `light`
 * variant: in the dark and light theme Mantine itself takes the corresponding shades (no own hex).
 */
export function KindBadge({ kind, size = 'sm' }: { readonly kind: CatalogKind; readonly size?: 'xs' | 'sm' }): JSX.Element {
  const color = kind === 'EventTemplate' ? 'violet' : kind === 'ElementTemplate' || kind === 'Element' ? 'cyan' : 'indigo';

  return (
    <Hint label={catalogKindHint(kind)} focusable>
      <Badge size={size} variant="light" color={color} tt="none" data-kind-badge={kind}>
        {catalogKindLabel(kind)}
      </Badge>
    </Hint>
  );
}
