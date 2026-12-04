import type { JSX } from 'react';
import { Alert, List, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { useTemplateVersionImpact } from './api';
import { diagnosticPlace, diagnosticText } from './diagnosticText';

/**
 * Що публікація версії шаблону зробить зі звітними наборами (PLAN.md 6.2) — для діалогу публікації версії: набори,
 * яким нова версія не дісталась джерелом, нові чи зниклі колонки таблиць.
 *
 * ⚠ Лише показ. Публікації не блокує: набір наздоганяє шаблон окремою редакцією. Коли зауваг немає, нічого не
 * показує; коли перевірка не вдалась — один рядок, бо мовчання читалося б як «наслідків немає».
 */
export function TemplateVersionImpactNote({
  templateVersionId,
  enabled,
}: {
  readonly templateVersionId: number;
  /** Питати лише при відкритому діалозі. */
  readonly enabled: boolean;
}): JSX.Element | null {
  const impact = useTemplateVersionImpact(templateVersionId, enabled);

  if (impact.error !== null) {
    return (
      <Text size="sm" c="dimmed" mb="sm" data-template-version-impact="failed">
        {t('reportDatasets.impact.failed')}
      </Text>
    );
  }

  const items = impact.data ?? [];
  if (items.length === 0) {
    return null;
  }

  return (
    <Alert color="statusWarning" mb="sm" title={t('reportDatasets.impact.title')} data-template-version-impact="">
      <Text size="sm" mb="xs">
        {t('reportDatasets.impact.lead')}
      </Text>
      <List size="sm" spacing="xs">
        {items.map((item, index) => {
          const place = diagnosticPlace(item);
          return (
            <List.Item key={index}>
              <strong>{place.length > 0 ? `${item.datasetCode} · ${place}: ` : `${item.datasetCode}: `}</strong>
              {diagnosticText(item)}
            </List.Item>
          );
        })}
      </List>
    </Alert>
  );
}
