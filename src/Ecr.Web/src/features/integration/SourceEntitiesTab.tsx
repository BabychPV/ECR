import { useMemo, useState, type JSX } from 'react';
import { Badge, Button, Group, Loader, Select, Stack, Table, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { RegistryDefDto, SourceEntityStatus } from '@/api/types';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { useSession } from '@/shared/session/useSession';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import type { RegistrySyncPolicy } from '@/features/sources/registrySyncPolicyApi';
import { canEditRegistrySyncPolicy, RegistrySyncPolicyModal } from '@/features/sources/RegistrySyncPolicyModal';
import { catalogKindHint, catalogKindLabel } from '@/features/mapping/piafCatalogApi';
import { Hint } from '@/shared/ui/Hint';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { AddSourceEntityModal, InfoMark } from './AddSourceEntityModal';
import { KeyAttributeModal, KeyedKinds } from './KeyAttributeModal';
import { ReclassifyEntitiesModal } from './ReclassifyEntitiesModal';
import { sourceEntityKind, sourceEntityLabel } from './sourceEntityKind';
import type { DataSource } from './dataSourceApi';
import { bindSourceEntityRegistry, SourceEntitiesQueryKey } from './sourceEntityApi';
import { useStreamsBySourceEntity } from './ConnectionCards';
import { InactiveEntityChip, SourceEntityActiveToggle } from './SourceEntityActiveToggle';
import { LazyPiSourceWizard, supportsPiWizard } from './piWizard/LazyPiSourceWizard';

/** Значення «не прив'язана» у виборі довідника: `Select` не приймає `null` як опцію. */
const Unbound = '';

/**
 * Чинна політика синку сутності (`D-212`) — з рядка `GET /api/v1/sources`:
 * `SourceEntityStatus` несе всі чотири поля обов'язковими, тож форма завжди
 * стартує з того, що лежить у базі, а не з типової.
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
 * Вкладка «Entities» шухляди з'єднання (`ФВ-13.11`, `ФВ-8.11`).
 *
 * ⛔ До неї сутність збору з вебу не заводилась узагалі — лише сідом чи SQL.
 * Тут: перелік сутностей цього з'єднання, кнопка «Додати» з каталогу джерела
 * і прив'язка кожної до довідника, без якої мапінг на поле довідника сервер
 * відхиляє.
 *
 * ⚠ Сутності — з того самого запиту `['sources']`, що й таблиця та вкладка
 * розкладу; довідники — з `queryKeys.registries.list()`, як у редакторі колонки.
 *
 * ✎ PI-FLOW-A (`D-597`, колега людини 09.12, «червоні» параметри): колонки — «Что в PI → Куда в ECR → Состояние»;
 * сутність підписана видом і ланцюгом власників; «Registry» → «Справочник, куда пишем», «Sync policy» →
 * «Если элемент исчез в PI»; кожен заголовок має підказку ⓘ.
 */
export function SourceEntitiesTab({
  source,
  readOnly = false,
}: {
  readonly source: DataSource;
  /** L9-18: лише перегляд (симуляція) — без «Додати», прив'язки й політики. */
  readonly readOnly?: boolean;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [adding, setAdding] = useState(false);
  const [wizard, setWizard] = useState(false);
  const [reclassifying, setReclassifying] = useState(false);
  const session = useSession();
  const [policyFor, setPolicyFor] = useState<number | null>(null);
  const [keyFor, setKeyFor] = useState<number | null>(null);

  const entities = useQuery({
    queryKey: SourceEntitiesQueryKey,
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
  });

  const registries = useQuery({
    queryKey: queryKeys.registries.list(),
    queryFn: () => apiFetch<RegistryDefDto[]>('/api/v1/registries'),
  });

  // fx-source-entity-active-toggle: розрахунок, що читає сутність, — у підтвердженні вимкнення (лише коли можна змінювати).
  const streams = useStreamsBySourceEntity(!readOnly);

  const bind = useMutation({
    // ⚠ Відмову показує `ErrorAlert` у рендері — без `handled` сітка додала б тост (L9-01).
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

  const own = entities.data.filter((entity) => entity.dataSourceId === source.id);
  const editing = own.find((entity) => entity.id === policyFor);
  const keying = own.find((entity) => entity.id === keyFor);

  return (
    <Stack gap="sm" data-entities-tab={source.code}>
      <Group justify="space-between">
        <Text size="xs" c="dimmed">
          {t('sources.registryHint')}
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
            {/* ✎ integ-pi-wizard-6: для PI SQL Client — майстер «Add PI data» (макет 11.12); стара форма лишається для решти. */}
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

      {/* ⛔ L10: відмова читання довідників — видно, а вибір вимкнено. */}
      {registries.isError && (
        <ErrorAlert error={registries.error} onRetry={() => void registries.refetch()} />
      )}
      {bind.error !== null && <ErrorAlert error={bind.error} />}

      {own.length === 0 ? (
        <Text size="sm" c="dimmed" data-entities-empty="">
          {t('sources.scheduleNoEntities')}
        </Text>
      ) : (
        <Table data-entities="">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>
                <Group gap="xs" wrap="nowrap">
                  {t('piflow.colWhat')}
                  <InfoMark name={t('piflow.colWhat')} hint={t('piflow.colWhatHint')} />
                </Group>
              </Table.Th>
              <Table.Th>
                <Group gap="xs" wrap="nowrap">
                  {t('piflow.colRegistry')}
                  <InfoMark name={t('piflow.colRegistry')} hint={t('piflow.colRegistryHint')} />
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
                  <InfoMark name={t('piflow.colMissing')} hint={t('piflow.colMissingHint')} />
                </Group>
              </Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {own.map((entity) => {
              const label = sourceEntityLabel(entity);
              const kind = sourceEntityKind(entity);

              return (
                <Table.Tr
                  key={entity.id}
                  data-entity-row={entity.code}
                  data-entity-active={entity.isActive ? 'true' : 'false'}
                  // Зчитувач екрана не бачить сірого як «вимкнено» — у назві рядка слово (як у картці з'єднання).
                  aria-label={entity.isActive ? undefined : `${label} — ${t('sources.inactive')}`}
                >
                  <Table.Td>
                    {/* Вид — над назвою: у вузькій колонці шухляди бейдж поруч із назвою стискався до «E…». */}
                    <Stack gap="xs" align="flex-start">
                      {kind !== null && (
                        <Hint label={catalogKindHint(kind)} focusable>
                          <Badge size="xs" variant="light" color="gray" data-entity-kind={kind}>
                            {catalogKindLabel(kind)}
                          </Badge>
                        </Hint>
                      )}
                      <Group gap="xs" wrap="nowrap">
                        <Text size="sm" {...(entity.isActive ? {} : { c: 'dimmed' as const })}>
                          {label}
                        </Text>
                        {!entity.isActive && <InactiveEntityChip code={entity.code} />}
                      </Group>
                    </Stack>
                    {entity.entityPath !== null && (
                      <Text size="xs" c="dimmed" ff="monospace">
                        {entity.entityPath}
                      </Text>
                    )}
                    {/* PI-FLOW-C2 (AC-8): атрибут ключа вʼюхи й шаблонів — видно і можна змінити після заведення. */}
                    {kind !== null && KeyedKinds.has(kind) && (
                      <Group gap="xs" wrap="nowrap" data-entity-key={entity.code}>
                        <Text size="xs" c="dimmed">
                          {t('piflow.keyAttribute')}: {entity.keyAttribute ?? t('piflow.keyAttributeByPiId')}
                        </Text>
                        {!readOnly && (
                          <Button size="xs" variant="subtle" onClick={() => setKeyFor(entity.id)} data-entity-key-edit={entity.code}>
                            {t('piflow.keyAttributeEdit')}
                          </Button>
                        )}
                      </Group>
                    )}
                  </Table.Td>
                  <Table.Td>
                    <Select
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
                      data-entity-registry={entity.code}
                    />
                    {entity.registryDefId == null && (
                      <Text size="xs" c="dimmed" data-entity-registry-note={entity.code}>
                        {t('piflow.registryNotBoundNote')}
                      </Text>
                    )}
                  </Table.Td>
                  <Table.Td>
                    <Stack gap="xs" align="flex-start">
                      {entity.lastRun === null ? (
                        <Text size="xs" c="dimmed">
                          {t('piflow.stateNever')}
                        </Text>
                      ) : (
                        <StatusBadge kind="collectionRun" state={entity.lastRun.status} />
                      )}
                      {!readOnly && (
                        <SourceEntityActiveToggle entity={entity} calcLabel={streams.get(entity.id)?.code ?? null} />
                      )}
                    </Stack>
                  </Table.Td>
                  <Table.Td>
                    {/* Політика — лише для прив'язаної сутності й лише з правом на дані довідника. */}
                    {!readOnly &&
                      entity.registryDefId != null &&
                      canEditRegistrySyncPolicy(session.data, entity.registryDefId) && (
                        <Button
                          variant="default"
                          onClick={() => setPolicyFor(entity.id)}
                          data-entity-sync-policy={entity.code}
                        >
                          {t('piflow.missingPolicyButton')}
                        </Button>
                      )}
                    {entity.registryDefId == null && (
                      <Text size="xs" c="dimmed">
                        {t('piflow.missingPolicyUnbound')}
                      </Text>
                    )}
                  </Table.Td>
                </Table.Tr>
              );
            })}
          </Table.Tbody>
        </Table>
      )}

      <AddSourceEntityModal
        // AN-40 / L9-27: стежка каталогу й обрана позиція належать одному з'єднанню.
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
    </Stack>
  );
}
