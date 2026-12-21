import { useMemo, useState, type JSX } from 'react';
import { Anchor, Badge, Button, Group, Loader, Select, Stack, Table, Text } from '@mantine/core';
import { Link } from 'react-router-dom';
import { notifications } from '@mantine/notifications';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { RegistryDefDto, SourceEntityStatus } from '@/api/types';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { can, useSession } from '@/shared/session/useSession';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import type { RegistrySyncPolicy } from '@/features/sources/registrySyncPolicyApi';
import { canEditRegistrySyncPolicy, RegistrySyncPolicyModal } from '@/features/sources/RegistrySyncPolicyModal';
import { catalogKindHint, catalogKindLabel } from '@/features/mapping/piafCatalogApi';
import { Hint } from '@/shared/ui/Hint';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { AddSourceEntityModal, InfoMark } from './AddSourceEntityModal';
import { KeyAttributeModal } from './KeyAttributeModal';
import { ReclassifyEntitiesModal } from './ReclassifyEntitiesModal';
import { ElementIdsModal } from './ElementIdsModal';
import { sourceEntityLabel } from './sourceEntityKind';
import { entityRowView, externalCalcHref, ownEntities, showUnboundNote } from './connectionPageModel';
import type { DataSource } from './dataSourceApi';
import { bindSourceEntityRegistry, SourceEntitiesQueryKey } from './sourceEntityApi';
import { useStreamsBySourceEntity } from './ConnectionCards';
import { InactiveEntityChip, SourceEntityActiveToggle } from './SourceEntityActiveToggle';
import { LazyPiSourceWizard, supportsPiWizard } from './piWizard/LazyPiSourceWizard';
import { SourceDeleteDialog } from './SourceDeleteDialog';
import type { SourceDeletionKind } from './sourceDeletionApi';

/** The "not bound" value in the reference choice: `Select` does not accept `null` as an option. */
const Unbound = '';

/** Service columns of the entity table do not wrap: at 1366 "by PI ID" and the "Change" button broke into two lines. */
const NoWrap = { whiteSpace: 'nowrap' } as const;
/** The entity name is read in full: the row wraps (even in the middle of a long word without spaces), not truncated. */
const WrapName = { overflowWrap: 'anywhere', whiteSpace: 'normal', minWidth: 0 } as const;

/**
 * The entity's effective sync policy (`D-212`) — from a `GET /api/v1/sources` row:
 * `SourceEntityStatus` carries all four fields as required, so the form always
 * starts from what is in the database, not from the default.
 */
function policyOf(row: SourceEntityStatus): RegistrySyncPolicy {
  return {
    onMissingInSource: row.onMissingInSource,
    validFromAttribute: row.validFromAttribute,
    validToAttribute: row.validToAttribute,
    validToInclusive: row.validToInclusive,
  };
}

/**
 * The "Entities" tab of the connection drawer (`FR-13.11`, `FR-8.11`).
 *
 * ⛔ Before it, a collection entity was not created from the web at all — only by seed or SQL.
 * Here: the list of this connection's entities, an "Add" button from the source catalog
 * and binding of each to a reference, without which the server rejects a mapping to a reference
 * field.
 *
 * ⚠ Entities come from the same `['sources']` query as the table and the
 * schedule tab; references — from `queryKeys.registries.list()`, as in the column editor.
 *
 * ✎ PI-FLOW-A (`D-597`, the person's colleague 09.12, "red" parameters): columns — "What is in PI → Where in ECR → State";
 * the entity is labelled with the kind and owner chain; "Registry" → "Reference where we write", "Sync policy" →
 * "If the element disappeared in PI"; every heading has an ⓘ hint.
 */
export function SourceEntitiesTab({
  source,
  readOnly = false,
}: {
  readonly source: DataSource;
  /** L9-18: view only (simulation) — without "Add", binding and policy. */
  readonly readOnly?: boolean;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [adding, setAdding] = useState(false);
  const [wizard, setWizard] = useState(false);
  const [reclassifying, setReclassifying] = useState(false);
  const [resolvingIds, setResolvingIds] = useState(false);
  const session = useSession();
  const [policyFor, setPolicyFor] = useState<number | null>(null);
  const [keyFor, setKeyFor] = useState<number | null>(null);
  // ✎ integ-source-delete-cascade: deleting an entity (row) or a stream ("Feeds" column) — a consequences dialog.
  const [deleting, setDeleting] = useState<{ kind: SourceDeletionKind; id: number; name: string } | null>(null);
  // A stream is deleted only by whoever manages it (the server also requires Calculation.ManageSourceBinding).
  const mayDeleteStream = !readOnly && can(session.data, 'Calculation.ManageSourceBinding');

  const entities = useQuery({
    queryKey: SourceEntitiesQueryKey,
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
  });

  const registries = useQuery({
    queryKey: queryKeys.registries.list(),
    queryFn: () => apiFetch<RegistryDefDto[]>('/api/v1/registries'),
  });

  // fx-source-entity-active-toggle: the calculation that reads the entity — in the disable confirmation; ux-sources-panel: and in the
  // "Feeds" column (a link to the calculation card) — so it is read in view mode too, if the person may see calculations.
  const streams = useStreamsBySourceEntity(!readOnly || can(session.data, 'Calculation.View'));

  const bind = useMutation({
    // ⚠ The refusal is shown by `ErrorAlert` in render — without `handled` the net would add a toast (L9-01).
    meta: { handled: true },
    mutationFn: ({ id, registryDefId }: { id: number; registryDefId: number | null }) =>
      bindSourceEntityRegistry(id, registryDefId),
    onSuccess: (entity) => {
      void queryClient.invalidateQueries({ queryKey: SourceEntitiesQueryKey });
      notifications.show({
        message: entity.registryDefId === null ? t('sources.registryUnbound') : t('sources.registryBound'),
      });
    },
  });

  const options = useMemo(
    () => [
      { value: Unbound, label: t('sources.registryNone') },
      ...(registries.data ?? []).map((registry) => {
        const name = localized(registry.nameL10n);

        return { value: String(registry.id), label: name.length > 0 ? name : registry.code };
      }),
    ],
    [registries.data],
  );

  if (entities.isError) {
    return <ErrorAlert error={entities.error} onRetry={() => void entities.refetch()} />;
  }

  if (entities.isPending) return <Loader size="sm" />;

  const own = ownEntities(entities.data, source.id);
  const editing = own.find((entity) => entity.id === policyFor);
  const keying = own.find((entity) => entity.id === keyFor);

  const rows = own.map((entity) => ({ entity, view: entityRowView(entity, streams) }));
  const mayOpenCalc = can(session.data, 'Calculation.View');

  return (
    <Stack gap="sm" data-entities-tab={source.code}>
      <Group justify="space-between" wrap="nowrap" align="flex-start">
        {/* ux-sources-panel: the "not bound" explanation — ONCE here, not five lines in every table row. */}
        <Text size="xs" c="dimmed" maw={760}>
          {t('sources.registryHint')}
          {showUnboundNote(rows.map((row) => row.view)) && (
            <Text span size="xs" c="dimmed" data-entities-unbound-note="">
              {` ${t('piflow.registryNotBoundNote')}`}
            </Text>
          )}
        </Text>
        {!readOnly && (
          <Group gap="xs" wrap="nowrap">
            {own.length > 0 && (
              <Hint label={t('piflow.reclassifyHint')}>
                <Button variant="default" onClick={() => setReclassifying(true)} data-reclassify-open="">
                  {t('piflow.reclassifyButton')}
                </Button>
              </Hint>
            )}
            {own.length > 0 && (
              <Hint label={t('piflow.elementIdsHint')}>
                <Button variant="default" onClick={() => setResolvingIds(true)} data-element-ids-open="">
                  {t('piflow.elementIdsButton')}
                </Button>
              </Hint>
            )}
            {/* ✎ integ-pi-wizard-6: for PI SQL Client — the "Add PI data" wizard (layout 11.12); the old form stays for the rest. */}
            {supportsPiWizard(source.transport) ? (
              <Button onClick={() => setWizard(true)} data-add-pi-data={source.code}>
                {t('piWizard.addPiData')}
              </Button>
            ) : (
              <Button onClick={() => setAdding(true)} data-add-entity-open="">
                {t('sources.addEntity')}
              </Button>
            )}
          </Group>
        )}
      </Group>

      {/* ⛔ L10: a reference read refusal — visible, and the choice is disabled. */}
      {registries.isError && (
        <ErrorAlert error={registries.error} onRetry={() => void registries.refetch()} />
      )}
      {bind.error !== null && <ErrorAlert error={bind.error} />}

      {own.length === 0 ? (
        <Text size="sm" c="dimmed" data-entities-empty="">
          {t('sources.scheduleNoEntities')}
        </Text>
      ) : (
        // ux-sources-panel: a full-width page — one row per entity; scrolling only as a fallback on a narrow screen.
        <Table.ScrollContainer minWidth={960} type="native">
          <Table verticalSpacing={6} data-entities="">
            <Table.Thead>
              <Table.Tr>
                <Table.Th>
                  <Group gap="xs" wrap="nowrap">
                    {t('piflow.colWhat')}
                    <InfoMark name={t('piflow.colWhat')} hint={t('piflow.colWhatHint')} />
                  </Group>
                </Table.Th>
                <Table.Th>{t('piflow.keyAttribute')}</Table.Th>
                <Table.Th>
                  <Group gap="xs" wrap="nowrap">
                    {t('piflow.colRegistry')}
                    <InfoMark
                      name={t('piflow.colRegistry')}
                      hint={`${t('piflow.colRegistryHint')} ${t('piflow.registryNotBoundNote')}`}
                    />
                  </Group>
                </Table.Th>
                <Table.Th>
                  <Group gap="xs" wrap="nowrap">
                    {t('sources.panel.colFeeds')}
                    <InfoMark name={t('sources.panel.colFeeds')} hint={t('sources.panel.colFeedsHint')} />
                  </Group>
                </Table.Th>
                <Table.Th>
                  <Group gap="xs" wrap="nowrap">
                    {t('piflow.colState')}
                    <InfoMark name={t('piflow.colState')} hint={t('piflow.colStateHint')} />
                  </Group>
                </Table.Th>
                <Table.Th>
                  <Group gap="xs" wrap="nowrap">
                    {t('piflow.colMissing')}
                    <InfoMark
                      name={t('piflow.colMissing')}
                      hint={`${t('piflow.colMissingHint')} (${t('piflow.missingPolicyUnbound')})`}
                    />
                  </Group>
                </Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {rows.map(({ entity, view }) => (
                <Table.Tr
                  key={view.id}
                  data-entity-row={view.code}
                  data-entity-active={view.isActive ? 'true' : 'false'}
                  // A screen reader does not see grey as "disabled" — the row name has a word (as in the connection card).
                  aria-label={view.isActive ? undefined : `${view.label} — ${t('sources.inactive')}`}
                >
                  <Table.Td>
                    {/* One row: kind · name (entity page: PI → attributes → where we write → methodology) · code. */}
                    {/* ✎ fx-b82-ui-meds: names are not truncated (tester b82: "HSE_Thermaloxidizer_Limi…" ×2 cannot be told apart) — they wrap, the hint stays. */}
                    <Group gap="xs" wrap="wrap" miw={0} align="baseline" data-entity-name-group="">
                      {view.kind !== null && (
                        <Hint label={catalogKindHint(view.kind)} focusable>
                          <Badge size="xs" variant="light" color="gray" tt="none" style={{ flexShrink: 0 }} data-entity-kind={view.kind}>
                            {catalogKindLabel(view.kind)}
                          </Badge>
                        </Hint>
                      )}
                      <Anchor
                        component={Link}
                        to={`?entity=${String(view.id)}`}
                        size="sm"
                        miw={0}
                        style={WrapName}
                        title={view.path ?? view.label}
                        {...(view.isActive ? {} : { c: 'dimmed' as const })}
                        data-entity-open={view.code}
                      >
                        {view.label}
                      </Anchor>
                      {view.label !== view.code && (
                        <Text size="xs" c="dimmed" ff="monospace" miw={0} style={WrapName} title={view.code}>
                          {view.code}
                        </Text>
                      )}
                      {!view.isActive && <InactiveEntityChip code={view.code} />}
                    </Group>
                  </Table.Td>
                  <Table.Td style={NoWrap}>
                    {/* PI-FLOW-C2 (AC-8): the key attribute of a view and templates — visible and changeable after creation. */}
                    {view.keyed ? (
                      <Group gap="xs" wrap="nowrap" data-entity-key={view.code}>
                        <Text size="xs" c="dimmed">
                          {view.keyAttribute ?? t('piflow.keyAttributeByPiId')}
                        </Text>
                        {!readOnly && (
                          <Button size="xs" variant="subtle" onClick={() => setKeyFor(view.id)} data-entity-key-edit={view.code}>
                            {t('piflow.keyAttributeEdit')}
                          </Button>
                        )}
                      </Group>
                    ) : (
                      <Text size="xs" c="dimmed">
                        —
                      </Text>
                    )}
                  </Table.Td>
                  <Table.Td>
                    <Select
                      size="xs"
                      miw={180}
                      aria-label={t('sources.registry')}
                      data={options}
                      value={entity.registryDefId == null ? Unbound : String(entity.registryDefId)}
                      disabled={readOnly || !registries.isSuccess || bind.isPending}
                      allowDeselect={false}
                      onChange={(value) =>
                        bind.mutate({
                          id: entity.id,
                          registryDefId: value === null || value === Unbound ? null : Number(value),
                        })
                      }
                      data-entity-registry={view.code}
                    />
                  </Table.Td>
                  <Table.Td style={NoWrap} data-entity-feeds={view.feeds?.code ?? ''}>
                    {view.feeds === null ? (
                      <Text size="xs" c="dimmed">
                        —
                      </Text>
                    ) : (
                      <Group gap="xs" wrap="nowrap">
                        {mayOpenCalc ? (
                          <Anchor component={Link} to={externalCalcHref(view.feeds)} size="sm" data-entity-feeds-open={view.feeds.code}>
                            {`→ ${view.feeds.code}`}
                          </Anchor>
                        ) : (
                          <Text size="sm">{`→ ${view.feeds.code}`}</Text>
                        )}
                        {mayDeleteStream && (
                          <Button
                            size="xs"
                            variant="subtle"
                            color="statusError"
                            onClick={() => setDeleting({ kind: 'CalcSubject', id: view.feeds!.id, name: view.feeds!.code })}
                            aria-label={t('sources.delete.streamAction', { code: view.feeds.code })}
                            data-stream-delete={view.feeds.code}
                          >
                            {t('sources.delete.action')}
                          </Button>
                        )}
                        {view.feeds.methodology !== null && (
                          <Text size="xs" c="dimmed" truncate="end" maw={120} title={t('sources.cards.methodology', { code: view.feeds.methodology })}>
                            {`· ${view.feeds.methodology}`}
                          </Text>
                        )}
                      </Group>
                    )}
                  </Table.Td>
                  <Table.Td style={NoWrap}>
                    <Group gap="xs" wrap="nowrap">
                      {entity.lastRun === null ? (
                        <Text size="xs" c="dimmed">
                          {t('piflow.stateNever')}
                        </Text>
                      ) : (
                        <StatusBadge kind="collectionRun" state={entity.lastRun.status} />
                      )}
                      {!readOnly && <SourceEntityActiveToggle entity={entity} calcLabel={view.feeds?.code ?? null} />}
                      {!readOnly && (
                        <Button
                          size="xs"
                          variant="subtle"
                          color="statusError"
                          onClick={() => setDeleting({ kind: 'SourceEntity', id: entity.id, name: entity.code })}
                          aria-label={t('sources.delete.entityAction', { code: view.code })}
                          data-entity-delete={view.code}
                        >
                          {t('sources.delete.action')}
                        </Button>
                      )}
                    </Group>
                  </Table.Td>
                  <Table.Td>
                    {/* The policy — only for a bound entity and only with the right to reference data. */}
                    {!readOnly && entity.registryDefId != null && canEditRegistrySyncPolicy(session.data, entity.registryDefId) ? (
                      <Button size="xs" variant="default" onClick={() => setPolicyFor(view.id)} data-entity-sync-policy={view.code}>
                        {t('piflow.missingPolicyButton')}
                      </Button>
                    ) : (
                      // The reason "bind a reference first" — in the heading hint and here for the screen reader, not as text in every row.
                      <Text size="xs" c="dimmed" title={view.bound ? undefined : t('piflow.missingPolicyUnbound')} data-entity-missing-unbound={view.bound ? undefined : view.code}>
                        —
                      </Text>
                    )}
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}

      <AddSourceEntityModal
        // AN-40 / L9-27: the catalog path and the chosen item belong to one connection.
        key={source.id}
        dataSourceId={source.id}
        sourceName={source.code}
        existing={own}
        opened={adding}
        onClose={() => setAdding(false)}
      />

      {wizard && (
        <LazyPiSourceWizard
          dataSourceId={source.id}
          dataSourceCode={source.code}
          existing={own}
          onClose={() => setWizard(false)}
        />
      )}

      {reclassifying && (
        <ReclassifyEntitiesModal dataSourceId={source.id} onClose={() => setReclassifying(false)} />
      )}

      {resolvingIds && <ElementIdsModal dataSourceId={source.id} onClose={() => setResolvingIds(false)} />}

      {keying !== undefined && (
        <KeyAttributeModal
          key={keying.id}
          entityId={keying.id}
          entityLabel={sourceEntityLabel(keying)}
          current={keying.keyAttribute ?? null}
          onClose={() => setKeyFor(null)}
          onSaved={() => void queryClient.invalidateQueries({ queryKey: SourceEntitiesQueryKey })}
        />
      )}

      {editing !== undefined && (
        <RegistrySyncPolicyModal
          key={editing.id}
          entityId={editing.id}
          entityLabel={sourceEntityLabel(editing)}
          current={policyOf(editing)}
          opened
          onClose={() => setPolicyFor(null)}
          onSaved={() => void queryClient.invalidateQueries({ queryKey: SourceEntitiesQueryKey })}
        />
      )}

      {deleting !== null && (
        <SourceDeleteDialog key={`:${deleting.id}`} kind={deleting.kind} id={deleting.id} name={deleting.name} opened onClose={() => setDeleting(null)} />
      )}
    </Stack>
  );
}
