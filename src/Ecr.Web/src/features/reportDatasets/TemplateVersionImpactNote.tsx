import type { JSX } from 'react';
import { Alert, List, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { useTemplateVersionImpact } from './api';
import { diagnosticPlace, diagnosticText } from './diagnosticText';

/**
 * What publishing a template version will do to report datasets (PLAN.md 6.2) — for the version publish dialog: datasets
 * that the new version did not reach through a source, new or vanished table columns.
 *
 * ⚠ Display only. It does not block publishing: a dataset catches up with the template in a separate revision. When there are no remarks, it shows
 * nothing; when the check failed — one line, because silence would read as «no consequences».
 */
export function TemplateVersionImpactNote({
  templateVersionId,
  enabled,
}: {
  readonly templateVersionId: number;
  /** Ask only while the dialog is open. */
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
