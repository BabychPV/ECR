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

/** Атрибути для перевірки: обраний — першим, далі атрибути шаблону за порядком каталогу; не більше `max`. */
export function previewAttributes(templateAttributes: readonly string[], focus: string | null, max: number): string[] {
  const ordered = focus === null ? [...templateAttributes] : [focus, ...templateAttributes.filter((name) => name.toLowerCase() !== focus.toLowerCase())];

  return ordered.slice(0, max);
}

/**
 * ✎ all1217-pi-data-flow (PI-FLOW v2): «перевірка на реальних значеннях» для шаблону елементів — поточні значення атрибутів
 * перших елементів (обраний елемент — лише його рядок) тим самим запитом за шаблоном, яким читатиме збір. Нічого не
 * зберігається.
 */
export function TemplateValues({ dataSourceId, picked }: { readonly dataSourceId: number; readonly picked: PickedObject }): JSX.Element {
  // Вузол шаблону вже прочитало дерево (`AfTree`, перша сторінка) — беремо його з кешу, без другого звернення до PI.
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
  // ⚠ Лише після переліку атрибутів шаблону: інакше перший запит пішов би з одним обраним атрибутом, а другий — з повним
  // набором (два читання PI замість одного).
  const preview = useQuery({ ...previewQuery(dataSourceId, request), enabled: node.isSuccess && attributes.length > 0 });

  return (
    <Stack gap="xs" data-wizard-template-values="">
      <Title order={4} size="h5" fw={500}>
        {t('piflow2.realValues')}
      </Title>
      <Text size="xs" c="dimmed">
        {t('piflow2.realValuesHint')}
      </Text>
      {node.isError ? (
        <SourceReadError error={node.error} onRetry={() => void node.refetch()} />
      ) : node.isPending ? (
        <Skeleton h={120} />
      ) : attributes.length === 0 ? (
        <Text size="sm" c="dimmed" data-wizard-template-no-attributes="">
          {t('piflow2.noAttributes')}
        </Text>
      ) : preview.isError ? (
        <SourceReadError error={preview.error} onRetry={() => void preview.refetch()} />
      ) : preview.isPending ? (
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
