import type { JSX } from 'react';
import { Skeleton, Stack, Text, Title } from '@mantine/core';
import { useQuery, useQueryClient, type InfiniteData } from '@tanstack/react-query';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import { PreviewTable } from './PreviewTable';
import { SourceReadError } from './SourceReadError';
import type { PickedObject } from './wizardModel';
import { afTreeNodeKey } from './AfTree';
import { previewQuery, templateNodeQuery, templatePreviewRequest, TemplatePreviewAttributes } from './wizardQueries';
import { keptRead } from '@/shared/ui/keptRead';

/** Attributes for the check: the chosen one first, then template attributes in catalog order; no more than `max`. */
export function previewAttributes(templateAttributes: readonly string[], focus: string | null, max: number): string[] {
  const ordered = focus === null ? [...templateAttributes] : [focus, ...templateAttributes.filter((name) => name.toLowerCase() !== focus.toLowerCase())];

  return ordered.slice(0, max);
}

/**
 * ✎ all1217-pi-data-flow (PI-FLOW v2): the "check on real values" for an element template — current values of the attributes
 * of the first elements (the chosen element — only its row) by the same template query by which collection will read. Nothing
 * is stored.
 */
export function TemplateValues({ dataSourceId, picked }: { readonly dataSourceId: number; readonly picked: PickedObject }): JSX.Element {
  // The template node was already read by the tree (`AfTree`, the first page) — we take it from the cache, without a second PI call.
  const client = useQueryClient();
  const fromTree = client.getQueryData<InfiniteData<components['schemas']['SourceCatalogPage']>>(
    afTreeNodeKey(dataSourceId, `?template=${picked.code}`),
  )?.pages[0];
  const node = useQuery({ ...templateNodeQuery(dataSourceId, picked.code), ...(fromTree === undefined ? {} : { initialData: fromTree }) });
  const templateAttributes = (node.data?.items ?? [])
    .filter((item) => item.kind === 'TemplateAttribute')
    .map((item) => item.code.slice(item.code.lastIndexOf('|') + 1));
  const attributes = previewAttributes(templateAttributes, picked.focus?.attribute ?? null, TemplatePreviewAttributes);
  const request = templatePreviewRequest(picked.code, attributes, picked.focus?.elementId ?? null);
  // ⚠ Only after the template attribute list: otherwise the first request would go with one chosen attribute, and the second — with the full
  // set (two PI reads instead of one).
  const preview = useQuery({ ...previewQuery(dataSourceId, request), enabled: node.data !== undefined && attributes.length > 0 });

  const nodeRead = keptRead(node);
  const previewRead = keptRead(preview);

  return (
    <Stack gap="xs" data-wizard-template-values="">
      <Title order={4} size="h5" fw={500}>
        {t('piflow2.realValues')}
      </Title>
      <Text size="xs" c="dimmed">
        {t('piflow2.realValuesHint')}
      </Text>
      {nodeRead.notice ?? previewRead.notice}
      {nodeRead.lost !== null ? (
        <SourceReadError error={node.error} onRetry={() => void node.refetch()} />
      ) : node.data === undefined ? (
        <Skeleton h={120} />
      ) : attributes.length === 0 ? (
        <Text size="sm" c="dimmed" data-wizard-template-no-attributes="">
          {t('piflow2.noAttributes')}
        </Text>
      ) : previewRead.lost !== null ? (
        <SourceReadError error={preview.error} onRetry={() => void preview.refetch()} />
      ) : preview.data === undefined ? (
        <Skeleton h={120} data-wizard-preview-loading="" />
      ) : (
        <>
          <PreviewTable testId="template" columns={preview.data.columns.map((column) => column.name)} rows={preview.data.rows} />
          <Text size="xs" c="dimmed" data-wizard-preview-meta="">
            {t('piWizard.previewMeta', {
              rows: preview.data.rows.length,
              seconds: (preview.data.elapsedMs / 1000).toFixed(1),
              columns: preview.data.columns.length,
            })}
          </Text>
        </>
      )}
    </Stack>
  );
}
