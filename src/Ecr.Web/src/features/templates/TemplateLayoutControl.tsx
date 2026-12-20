import type { JSX } from 'react';
import { Badge, Group, Select, Text } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import { Hint } from '@/shared/ui/Hint';
import { showApiError, showDone } from '@/shared/ui/notify';

/** The template version layout (D-474): a copy per month or year with months in columns. */
export type TemplateLayout = components['schemas']['TemplateLayout'];

type SetTemplateLayoutRequest = components['schemas']['SetTemplateLayoutRequest'];
type TemplateLayoutDto = components['schemas']['TemplateLayoutDto'];

/** The order of options in the list: the existing behaviour first. */
const Layouts: readonly TemplateLayout[] = ['PerMonthCopies', 'YearWithMonthColumns'];

/**
 * ✎ D-474: `PUT /template-versions/{id}/layout` `{ layout }`, the `Template.Edit` right.
 *
 * ⛔ Only a draft without documents: otherwise the server answers `409 ECR-SCHM-0409`
 * (`err.ECR-SCHM-0409.templateLayoutBreaking`) — the refusal text is shown by the general `showApiError` path.
 */
export function setTemplateLayout(templateVersionId: number, layout: TemplateLayout): Promise<TemplateLayoutDto> {
  return apiFetch<TemplateLayoutDto>(`/api/v1/template-versions/${String(templateVersionId)}/layout`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ layout } satisfies SetTemplateLayoutRequest),
  });
}

/**
 * The layout label — as LITERALS of keys (the catalog guard `EndpointCoverageTests` reads only literals).
 */
export function templateLayoutLabel(layout: TemplateLayout): string {
  return layout === 'YearWithMonthColumns'
    ? t('template.layout.yearWithMonthColumns')
    : t('template.layout.perMonthCopies');
}

/**
 * The "Layout" of a template version in the constructor (D-474, item 2).
 *
 * ⚠ A draft with the `Template.Edit` right (`editable`) — a list of two options, written at once on choosing (like the other
 * version properties, there is no separate "Save" button). A published / retired version — a read-only
 * badge with a hint (the layout changes only with a new version).
 *
 * ⚠ After the write the version structure (`templates.version`) and both version lists
 * (`allVersionsOf`, `allVersionsBatch`) are re-read: a list row carries `layout` too. There is no second cache key.
 */
export function TemplateLayoutControl({
  templateVersionId,
  layout,
  editable,
  onSaved,
}: {
  readonly templateVersionId: number;
  readonly layout: TemplateLayout;
  readonly editable: boolean;
  readonly onSaved?: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();

  const save = useMutation({
    mutationFn: (next: TemplateLayout) => setTemplateLayout(templateVersionId, next),
    onSuccess: async () => {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(templateVersionId) }),
        queryClient.invalidateQueries({ queryKey: queryKeys.templates.allVersionsOf() }),
        queryClient.invalidateQueries({ queryKey: queryKeys.templates.allVersionsBatch() }),
      ]);
      showDone(t('template.layout.saved'));
      onSaved?.();
    },
    onError: showApiError,
  });

  if (!editable) {
    return (
      <Group gap="xs" mb="sm" data-template-layout="readonly">
        <Text size="sm" c="dimmed">
          {t('template.layout.label')}
        </Text>
        {/* ⛔ `Hint`, not Mantine `Tooltip`: that one pulls `@floating-ui/react` into the entry chunk (+4.5 KB gzip on EVERY
            route; CI 43021468537 — `DocumentsPage` 253.0 KB with the 250 limit, D-132). */}
        <Hint label={t('template.layout.hint')} focusable>
          <Badge variant="light" color="gray" data-template-layout-value={layout}>
            {templateLayoutLabel(layout)}
          </Badge>
        </Hint>
      </Group>
    );
  }

  // ⚠ While the write is in flight — we show the just chosen value; a refusal returns the server value (`layout` did not change).
  const shown = save.isPending ? (save.variables ?? layout) : layout;

  return (
    <Select
      mb="sm"
      size="xs"
      miw={280}
      maw={420}
      label={t('template.layout.label')}
      description={t('template.layout.hint')}
      data={Layouts.map((value) => ({ value, label: templateLayoutLabel(value) }))}
      value={shown}
      allowDeselect={false}
      disabled={save.isPending}
      onChange={(value) => {
        if (value === null || value === layout) return;
        save.mutate(value as TemplateLayout);
      }}
      data-template-layout="editable"
    />
  );
}
