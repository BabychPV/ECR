import type { JSX } from 'react';
import { Badge } from '@mantine/core';
import { catalogKindHint, catalogKindLabel, type CatalogKind } from '@/features/mapping/piafCatalogApi';
import { Hint } from '@/shared/ui/Hint';

/**
 * Бейдж виду об'єкта PI (макет 11.12: подія — фіолетовий, елемент — блакитний). Кольори — палітра теми з варіантом
 * `light`: у темній і світлій темі Mantine сам бере відповідні відтінки (без власних hex).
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
