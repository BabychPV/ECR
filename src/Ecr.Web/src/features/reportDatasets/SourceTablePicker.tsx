import type { JSX } from 'react';
import { Select, SimpleGrid } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { TemplateStructureDto } from '@/api/types';
import { templatesListQuery, templateVersionsQuery } from '@/features/templates/templateQueries';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { truncatedOption } from '@/shared/ui/truncatedOption';
import type { DatasetSourceShape } from './draftModel';

/** Незавершений вибір таблиці джерела: кожен наступний рівень скидається зміною попереднього. */
export interface SourcePick {
  readonly templateCode: string | null;
  readonly sheetCode: string | null;
  readonly tableCode: string | null;
  readonly shape: DatasetSourceShape;
}

export const EmptySourcePick: SourcePick = { templateCode: null, sheetCode: null, tableCode: null, shape: 'Wide' };

function nameWithCode(name: string, code: string): string {
  return name.length > 0 && name !== code ? `${name} (${code})` : code;
}

function loadError(cause: unknown): string | undefined {
  if (cause === null || cause === undefined) {
    return undefined;
  }

  const forbidden = cause instanceof EcrApiError && cause.problem.status === 403;
  return forbidden ? t('reportDatasets.pick.forbidden') : t('reportDatasets.pick.loadFailed');
}

/**
 * Вибір таблиці шаблону для джерела набору: шаблон → аркуш → таблиця → форма рядків. Аркуші й таблиці беруться з
 * останньої опублікованої версії шаблону: вʼюху таблиці (`rpt.tbl_…`) має лише опублікована. Потребує `Template.View`.
 */
export function SourceTablePicker({
  value,
  onChange,
}: {
  readonly value: SourcePick;
  readonly onChange: (next: SourcePick) => void;
}): JSX.Element {
  const templates = useQuery(templatesListQuery);
  const template = (templates.data?.items ?? []).find((item) => item.code === value.templateCode);

  const versions = useQuery({ ...templateVersionsQuery(template?.id), enabled: template !== undefined });
  const versionId = (versions.data?.items ?? [])
    .filter((version) => version.status === 'Published')
    .reduce<number | null>((best, version) => (best === null || version.id > best ? version.id : best), null);

  const structure = useQuery({
    queryKey: queryKeys.templates.version(versionId ?? 0),
    queryFn: () => apiFetch<TemplateStructureDto>(`/api/v1/template-versions/${String(versionId)}/structure`),
    enabled: versionId !== null,
  });

  const sheets = structure.data?.sheets ?? [];
  const sheet = sheets.find((item) => item.code === value.sheetCode);
  const noPublished = template !== undefined && versions.data !== undefined && versionId === null;

  return (
    <SimpleGrid cols={{ base: 1, sm: 2 }} spacing="sm">
      <Select
        label={t('reportDatasets.pick.template')}
        searchable
        nothingFoundMessage={t('reportDatasets.pick.nothingFound')}
        data={[
          ...(templates.data?.items ?? [])
            .filter((item) => !item.isArchived)
            .map((item) => ({ value: item.code, label: nameWithCode(localized(item.nameL10n), item.code) })),
          ...truncatedOption(templates.data),
        ]}
        value={value.templateCode}
        error={loadError(templates.error) ?? (noPublished ? t('reportDatasets.pick.noPublished') : undefined)}
        onChange={(code) => onChange({ ...EmptySourcePick, shape: value.shape, templateCode: code })}
      />
      <Select
        label={t('reportDatasets.pick.sheet')}
        searchable
        disabled={versionId === null}
        nothingFoundMessage={t('reportDatasets.pick.nothingFound')}
        data={sheets.map((item) => ({ value: item.code, label: nameWithCode(localized(item.nameL10n), item.code) }))}
        value={value.sheetCode}
        error={loadError(versions.error ?? structure.error)}
        onChange={(code) => onChange({ ...value, sheetCode: code, tableCode: null })}
      />
      <Select
        label={t('reportDatasets.pick.table')}
        searchable
        disabled={sheet === undefined}
        nothingFoundMessage={t('reportDatasets.pick.nothingFound')}
        data={(sheet?.tables ?? []).map((item) => ({ value: item.code, label: nameWithCode(localized(item.nameL10n), item.code) }))}
        value={value.tableCode}
        onChange={(code) => onChange({ ...value, tableCode: code })}
      />
      <Select
        label={t('reportDatasets.pick.shape')}
        description={t('reportDatasets.pick.shapeHint')}
        inputWrapperOrder={['label', 'input', 'description', 'error']}
        allowDeselect={false}
        data={[
          { value: 'Wide', label: t('reportDatasets.shape.wide') },
          { value: 'MonthRows', label: t('reportDatasets.shape.monthRows') },
          { value: 'PermitFact', label: t('reportDatasets.shape.permitFact') },
        ]}
        value={value.shape}
        onChange={(shape) => onChange({ ...value, shape: shape === 'MonthRows' || shape === 'PermitFact' ? shape : 'Wide' })}
      />
    </SimpleGrid>
  );
}
