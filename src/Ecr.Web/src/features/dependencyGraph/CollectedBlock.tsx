import type { JSX } from 'react';
import { List, Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { sourceEntityLabel } from '@/features/mapping/piafCatalogApi';
import type { CollectedFrom } from './graphView';

/**
 * PI-FLOW-B (`D-600`, human's Q3 "where the methodology gets its data — read it in the project"): which collection entities (PI etc.) write into
 * the template's tables — `collects` edges. An entity label is "kind · owner › code", evidence — "table.column ← field".
 */
export function CollectedBlock({ items }: { readonly items: readonly CollectedFrom[] }): JSX.Element | null {
  if (items.length === 0) return null;

  return (
    <Stack gap="xs" data-graph-collected="">
      <Text size="sm" fw={600}>
        {t('piflow.graphCollected')}
      </Text>
      <Text size="xs" c="dimmed">
        {t('piflow.graphCollectedHint')}
      </Text>
      <List size="sm" spacing="xs">
        {items.map((item) => (
          <List.Item key={item.entityId}>
            {t('piflow.graphCollectedItem', {
              source: item.sourceCode,
              entity: sourceEntityLabel(item.entityKind, item.ownerCode, item.entityCode),
            })}
            {item.details.length > 0 && (
              <Text size="xs" c="dimmed">
                {item.details.join('; ')}
              </Text>
            )}
          </List.Item>
        ))}
      </List>
    </Stack>
  );
}
