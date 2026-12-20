import { routes } from '@/app/routes';
import { noSourcesYet, SourcesSetupLink } from '@/features/integration/SourcesSetupLink';
import { useMemo, useState, type JSX } from 'react';
import { Alert, Button, Select, Text } from '@mantine/core';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { MappingPreview, SourceEntityStatus } from '@/api/types';
import { WindowDays, fetchMappingPreview, windowFrom } from '@/features/mapping/api';
import { LazyCreateMappingModal } from '@/features/mapping/lazyCreateMappingModal';
import { MappingGaps } from '@/features/mapping/MappingGaps';
import { MappingRows } from '@/features/mapping/MappingRows';
import { can, useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { PageHeader } from '@/shared/ui/PageHeader';
import { useUrlNumber } from '@/shared/ui/useUrlState';
import { t } from '@/shared/i18n';
import { FilterRow } from '@/shared/ui/FilterBar';

/**
 * Preview of the mapping on real source rows (`FR-13.14`).
 *
 * ⛔ Before this screen, a mapping was verified by whether collection worked or not.
 * A mapping without a preview is a nightly job that one morning will bring the wrong
 * numbers, and this will be learned from a report.
 *
 * ⚠ "Real rows" means what is already collected (`ext.RawDataPoint`), not reading from
 * the source live. A preview that goes into a foreign system would show a network
 * error exactly when someone is looking at it.
 *
 * ⚠ The selected entity lives **in the URL** (`FR-14.29`): a link to a specific
 * gap can be sent to the person who will fix it.
 */
export function MappingPreviewPage(): JSX.Element {
  const [entityId, setEntityId] = useUrlNumber('entity');
  const [createOpened, setCreateOpened] = useState(false);
  const session = useSession();
  const queryClient = useQueryClient();
  // ⛔ L9-18: under simulation the server rejects EVERY non-GET (`ECR-SIM-0403`), while `can()` sees the rights of the TARGET:
  // "Add mapping", pause, delete and unit change would stay active and fail with `403` (like `SheetActions`).
  const mayManage = can(session.data, 'Integration.Manage') && session.data?.isSimulation !== true;

  const sources = useQuery({
    queryKey: ['sources'],
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
  });

  // Connection of the selected entity: the name catalog lives on the connection, not on
  // the entity (`GET /api/v1/data-sources/{id}/catalog`).
  const dataSourceId = (sources.data ?? []).find((source) => source.id === entityId)?.dataSourceId;

  // ⚠ The window is computed ONCE per mount. Otherwise every render would shift
  // the bounds by milliseconds, `queryKey` would change and the page would re-query
  // the server endlessly.
  const window = useMemo(() => windowFrom(new Date()), []);

  const preview = useQuery({
    queryKey: ['mapping-preview', entityId, window.fromUtc],
    queryFn: () => fetchMappingPreview(entityId ?? 0, window),
    enabled: entityId !== null,
  });

  return (
    <>
      <PageHeader
        title={t('mapping.title')}
        // ✎ DOCUX (UI review 27.11): no sources — no entity choice (the empty state below leads to Sources).
        actions={
          noSourcesYet(sources.data) ? undefined : (
          <FilterRow>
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

            {/* ⛔ Gap 1 of the parity directive: before this button, creating
                a mapping had only one path — manual SQL. */}
            {entityId !== null && mayManage && (
              <Button variant="default" onClick={() => setCreateOpened(true)}>
                {t('mapping.create')}
              </Button>
            )}
          </FilterRow>
          )
        }
      />

      {entityId !== null && (
        <LazyCreateMappingModal
          sourceEntityId={entityId}
          // ⚠ The connection is taken from the already loaded list of entities —
          // the page makes no separate request. Until the list arrives,
          // the prop is absent entirely (`exactOptionalPropertyTypes`: `undefined` in
          // a prop and an absent prop are different things), and the form stays without
          // the catalog button (`FR-13.13`).
          {...(dataSourceId === undefined ? {} : { dataSourceId })}
          opened={createOpened}
          onClose={() => setCreateOpened(false)}
          onCreated={() => void queryClient.invalidateQueries({ queryKey: ['mapping-preview', entityId] })}
        />
      )}

      {/*
       * ⛔ The entity list error is shown SEPARATELY from the preview error:
       * an unavailable list leaves the selection itself empty, and silent emptiness in
       * it would read as "no sources configured" (`FR-14.22`).
       */}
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

      {noSourcesYet(sources.data) ? null : entityId === null ? (
        <Text c="dimmed">{t('mapping.pickHint')}</Text>
      ) : (
        <AsyncBoundary<MappingPreview>
          isPending={preview.isPending}
          error={preview.error}
          data={preview.data}
          skeleton="table"
          onRetry={() => void preview.refetch()}
        >
          {(data) => (
            <>
              <Text size="sm" c="dimmed" mb="xs">
                {t('mapping.window', { days: WindowDays, points: data.pointsSeen })}
              </Text>

              {/* ⛔ A truncated series gives a number that LOOKS right: `Sum` is simply
                  smaller, `Last` is simply different. Staying silent about this would mean the
                  preview lies exactly where people look at it. */}
              {data.isTruncated && (
                <Alert color="statusWarning" mb="md" title={t('mapping.truncated')}>
                  {t('mapping.truncatedHint')}
                </Alert>
              )}

              <MappingGaps preview={data} />
              <MappingRows preview={data} allowed={mayManage} />
            </>
          )}
        </AsyncBoundary>
      )}
    </>
  );
}
