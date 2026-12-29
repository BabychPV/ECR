import { Suspense, useMemo, useState, type JSX } from 'react';
import { Loader, Select, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { SourceEntityStatus } from '@/api/types';
import { t } from '@/shared/i18n';
import { sourceEntityKind, sourceEntityLabel } from '@/features/integration/sourceEntityKind';
import { Banner } from '@/shared/ui/Banner';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { keptRead } from '@/shared/ui/keptRead';
import { problemText } from '@/shared/ui/problemText';
import type { DataSource } from '@/features/integration/dataSourceApi';
import { SourceEntitiesQueryKey } from '@/features/integration/sourceEntityApi';
import { fetchEventTemplates, fetchSourceEventMaps, type SourceEventMap } from './sourceEventsApi';
import { TruncatedListNote } from '@/shared/ui/TruncatedListNote';
import { fetchDocuments, isEventsNotConfigured, SourceEventsKeys } from './sourceEventsData';
import { SourceEventFrequency } from './SourceEventFrequency';
import { SourceEventMapsPanel } from './SourceEventMapsPanel';
import { SourceEventsTable } from './SourceEventsTable';
import { DialogNotLoaded, lazyPart, PanelNotLoaded } from '@/shared/ui/lazyPart';

/** An attribute is never an event template (neither an element attribute, nor a template one, nor an event template one). */
const AttributeKinds: ReadonlySet<string | null> = new Set(['Attribute', 'TemplateAttribute', 'EventTemplateAttribute']);

/**
 * The mapping form is behind `import()`: the "column ↔ attribute" grid, the correspondence editor and the probe are needed only by
 * whoever pressed "Create" or "Edit", not everyone who opened the tab.
 */
const SourceEventMapModal = lazyPart(() =>
  import('./SourceEventMapModal').then((module) => ({ default: module.SourceEventMapModal })), DialogNotLoaded);

/**
 * The "PI bindings by row window" section (HSE301 A1) is behind `import()`: the form with the column grid and the source list are
 * needed only by whoever opened the tab; the sources page, and even more so the document page, do not evaluate them.
 */
const RowWindowMapsPanel = lazyPart(() =>
  import('./RowWindowMapsPanel').then((module) => ({ default: module.RowWindowMapsPanel })), PanelNotLoaded);

type Editing ={ readonly mode: 'create' } | { readonly mode: 'edit'; readonly map: SourceEventMap };

/**
 * The "PI events" tab of the connection drawer (HSE301 A6, FEATURE-HSE301-VIEW §10.6): the event-template entity of this
 * connection → its event mappings and the table of events from PI.
 *
 * ⚠ Entity = event template (`SourceEntity.Code` is the template name from the catalog). The entity list is the same request
 * `['sources']` as the Entities tab.
 *
 * ⛔ `canManage = false` means no create, change, pause, delete and "Fetch from PI now": the buttons are ABSENT, not
 * disabled. The tab itself in the drawer is currently shown only with `Integration.Manage`, because the entity list
 * (`GET /api/v1/sources`) requires exactly that.
 */
export function SourceEventsTab({
  source,
  canManage,
  canEditSchedule = false,
}: {
  readonly source: DataSource;
  readonly canManage: boolean;

  /**
   * Q-2: `Integration.EditSchedule` outside the simulation: event sync frequency (entity schedule). Without the right the field is ABSENT:
   * the server returns the schedule list only with it.
   */
  readonly canEditSchedule?: boolean;
}): JSX.Element {
  const [chosen, setChosen] = useState<number | null>(null);
  const [editing, setEditing] = useState<Editing | null>(null);

  const entities = useQuery({
    queryKey: SourceEntitiesQueryKey,
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
  });

  // ✎ PI-FLOW-A (`D-597`): only an entity that is not an attribute can be an event template; the person's colleague saw `Name_En` here on 09.12
  // (an "Event template" = an element attribute). An attribute is never an event template.
  const own = useMemo(
    () =>
      (entities.data ?? []).filter(
        (entity) => entity.dataSourceId === source.id && !AttributeKinds.has(sourceEntityKind(entity)),
      ),
    [entities.data, source.id],
  );

  const entity = own.find((item) => item.id === chosen) ?? own[0];

  const templates = useQuery({
    queryKey: SourceEventsKeys.templates(source.id),
    queryFn: () => fetchEventTemplates(source.id),
    retry: false,
  });

  const maps = useQuery({
    queryKey: SourceEventsKeys.maps(entity?.id ?? 0),
    queryFn: () => fetchSourceEventMaps(entity?.id),
    enabled: entity !== undefined,
  });

  const documentsPage = useQuery({ queryKey: SourceEventsKeys.documents, queryFn: fetchDocuments });
  const documents = documentsPage.data?.items;

  const { lost, notice } = keptRead(entities);
  if (lost !== null) return lost;

  if (entities.data === undefined) return <Loader size="sm" />;

  if (entity === undefined) {
    return (
      <Text size="sm" c="dimmed" data-source-events-no-entities="">
        {t('sourceEvents.noEntities')}
      </Text>
    );
  }

  const notConfigured = templates.isError && isEventsNotConfigured(templates.error);

  return (
    <Stack gap="sm" data-source-events-tab={source.code}>
      {notice}
      <Select
        label={t('sourceEvents.entity')}
        description={t('sourceEvents.entityHint')}
        data={own.map((item) => ({ value: String(item.id), label: sourceEntityLabel(item) }))}
        value={String(entity.id)}
        allowDeselect={false}
        onChange={(value) => setChosen(value === null ? null : Number(value))}
        data-source-events-entity=""
      />

      {canEditSchedule && (
        // ⚠ A new entity is a new form: one entity's frequency draft does not carry over to another.
        <SourceEventFrequency key={entity.id} sourceEntityId={entity.id} dataSource={source.code} />
      )}

      {/* ⛔ "Not configured" is an informational state with the server text (the setting key name), not an error
          and not an empty list; the table of events already synchronized earlier stays visible. */}
      {notConfigured && (
        <Banner
          tone="info"
          title={t('sourceEvents.notConfiguredTitle')}
          text={problemText(templates.error).detail ?? t('sourceEvents.notConfiguredText')}
          testId="source-events-not-configured"
        />
      )}
      {templates.isError && !notConfigured && (
        <ErrorAlert error={templates.error} onRetry={() => void templates.refetch()} />
      )}

      {/* PSS-19c / L4: documents were read only up to the safety limit, and this is said directly. */}
      <TruncatedListNote list={documentsPage.data} />

      <SourceEventMapsPanel
        maps={maps}
        documents={documents ?? []}
        canManage={canManage}
        onCreate={() => setEditing({ mode: 'create' })}
        onEdit={(map) => setEditing({ mode: 'edit', map })}
        sourceEntityId={entity.id}
      />

      <SourceEventsTable
        sourceEntityId={entity.id}
        maps={maps.data ?? []}
        documents={documents ?? []}
        canManage={canManage}
        onCreateMap={() => setEditing({ mode: 'create' })}
      />

      <Suspense fallback={<Loader size="sm" />}>
        <RowWindowMapsPanel
          sourceEntityId={entity.id}
          entities={own}
          documents={documents ?? []}
          canManage={canManage}
        />
      </Suspense>

      {canManage && editing !== null && (
        <Suspense fallback={<Loader size="sm" />}>
          <SourceEventMapModal
            key={editing.mode === 'edit' ? `edit-${editing.map.id}` : 'create'}
            dataSourceId={source.id}
            sourceEntityId={entity.id}
            template={entity.code}
            map={editing.mode === 'edit' ? editing.map : null}
            documents={documents ?? []}
            onClose={() => setEditing(null)}
          />
        </Suspense>
      )}
    </Stack>
  );
}
