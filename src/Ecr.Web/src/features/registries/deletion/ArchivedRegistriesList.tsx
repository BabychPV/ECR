import type { JSX } from 'react';
import { Anchor, List, Paper, Text } from '@mantine/core';
import { Link } from 'react-router-dom';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import { useArchivedRegistries } from './registryDeletion';

/**
 * ✎ 29.11 (P-1129-REGDEL): архівовані довідники на сторінці «Довідники» — у загальному переліку (і в пікерах) їх
 * немає, тож повернути чи видалити їх можна лише звідси (посилання на опис довідника з панеллю «Архів і видалення»).
 * Рендерить сторінка лише з правом `Registry.Delete`; порожній перелік не малюється зовсім.
 */
export function ArchivedRegistriesList(): JSX.Element | null {
  const archived = useArchivedRegistries(true);
  const items = archived.data ?? [];
  if (items.length === 0) return null;

  return (
    <Paper withBorder p="sm" mt="lg" data-archived-registries="">
      <Text fw={600} mb="xs">
        {t('registries.deletion.archivedList')}
      </Text>
      <List size="sm">
        {items.map((registry) => (
          <List.Item key={registry.id}>
            <Anchor component={Link} to={`/admin/registries/${encodeURIComponent(registry.code)}/definition`} size="sm">
              {`${localized(registry.nameL10n) || registry.code} (${registry.code})`}
            </Anchor>
          </List.Item>
        ))}
      </List>
    </Paper>
  );
}
