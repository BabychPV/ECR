import { noSourcesYet, SourcesSetupLink } from '@/features/integration/SourcesSetupLink';
import { Suspense, useEffect, type JSX } from 'react';
import { Select, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { SourceEntityStatus } from '@/api/types';
import { routes } from '@/app/routes';
import { can, useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { PageHeader } from '@/shared/ui/PageHeader';
import { useUrlNumber } from '@/shared/ui/useUrlState';
import { t } from '@/shared/i18n';
import { lazyPart, PanelNotLoaded } from '@/shared/ui/lazyPart';
import { preloadPart } from '@/shared/ui/partFailures';

/**
 * The entity pipeline is a separate chunk (`D-132`): without a selected entity the screen shows only the selection, and the pipeline would pull into
 * the route the schedule editor (`NumberInput`/`Switch`), mapping rows and gaps, the new mapping dialog with the PI AF
 * catalog. It is preloaded - as soon as the URL has `?entity=` or the entity list arrives (see `useEffect`
 * below), i.e. in parallel with the list request, not after it. Style - `loadX`/`lazy(async () => ...)`, as
 * `GroupsPage.tsx`.
 */
const loadEntityPipeline = () => import('@/features/pipeline/EntityPipeline');
const EntityPipeline = lazyPart(async () => ({ default: (await loadEntityPipeline()).EntityPipeline }), PanelNotLoaded);

/**
 * Data pipeline editor (`FR-14.3`, area 9; `B21` §7).
 *
 * ⚠ The pipeline is the one the system ACTUALLY executes for a source entity:
 * connection → schedule → collection → mapping → write to document. The declarative
 * pipeline of `B22` §2 (`join`/`group`/`compute`/`script`) does not exist on the server
 * (`BE-21c` is undefined, `D-235`), and inventing it in a screen without endpoints
 * is not allowed: such an editor would save nothing.
 *
 * ⛔ Each step shows the real window points AFTER itself (`B21` §7: "preview
 * of data after each step on a real sample"), and a step that
 * narrows the set to zero is highlighted. Editing - with existing components on
 * existing endpoints: schedule (`/api/v1/collection-schedules`), mappings
 * (`/api/v1/entity-field-maps`: create, pause, resume, remove).
 */
export function PipelinePage(): JSX.Element {
  const [entityId, setEntityId] = useUrlNumber('entity');
  const session = useSession();
  // ⛔ L9-18: under simulation the server rejects EVERY non-GET (`ECR-SIM-0403`); `can()` sees the TARGET's permissions.
  const mayManage = can(session.data, 'Integration.Manage') && session.data?.isSimulation !== true;

  const sources = useQuery({
    queryKey: ['sources'],
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
  });

  const entity = (sources.data ?? []).find((source) => source.id === entityId);

  // Pipeline chunk - in advance: the entity is already selected in the URL or the list to choose from has arrived.
  const likely = entityId !== null || sources.data !== undefined;
  useEffect(() => {
    if (likely) preloadPart(loadEntityPipeline);
  }, [likely]);

  return (
    <>
      <PageHeader
        title={t('pipeline.title')}
        // LOW: a screen without a description - one sentence on what it is and what it is for.
        meta={t('pipeline.description')}
        // ✎ DOCUX (UI review 27.11): no sources - there is no entity selection (the empty state below leads to Sources).
        actions={
          noSourcesYet(sources.data) ? undefined : (
          <Select
            size="xs"
            miw={260}
            label={t('mapping.entity')}
            placeholder={t('mapping.pick')}
            value={entityId === null ? null : String(entityId)}
            onChange={(value) => setEntityId(value === null ? null : Number(value))}
            data={(sources.data ?? []).map((source) => ({
              value: String(source.id),
              label: source.displayName ?? source.code,
            }))}
          />
          )
        }
      />

      {/* ⛔ Entity list failure - separately: otherwise an empty selection would be read
          as "no sources configured" (`FV-14.22`). */}
      <AsyncBoundary<SourceEntityStatus[]>
        isPending={sources.isPending}
        error={sources.error}
        data={sources.data}
        isEmpty={(all) => all.length === 0}
        emptyTitle={t('sources.empty')}
        emptyHint={t('sources.emptyHint')}
        emptyAction={<SourcesSetupLink href={routes.adminSources.path} />}
        onRetry={() => void sources.refetch()}
      >
        {() => null}
      </AsyncBoundary>

      {noSourcesYet(sources.data) ? null : entity === undefined ? (
        <Text c="dimmed">{t('pipeline.pickHint')}</Text>
      ) : (
        <Suspense fallback={null}>
          <EntityPipeline
            key={entity.id}
            entity={entity}
            allowed={mayManage}
            sourcesHref={routes.adminSources.path}
          />
        </Suspense>
      )}
    </>
  );
}
