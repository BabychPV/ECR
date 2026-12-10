import type { JSX } from 'react';
import { List, Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { sourceEntityLabel } from '@/features/mapping/piafCatalogApi';
import type { CollectedFrom } from './graphView';

/**
 * PI-FLOW-B (`D-600`, Q3 людини «звідки методика бере дані — читай в проекті»): які сутності збору (PI тощо) пишуть у
 * таблиці шаблону — ребра `collects`. Підпис сутності — «вид · власник › код», докази — «таблиця.колонка ← поле».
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
