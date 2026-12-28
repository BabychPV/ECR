import { useMemo, useState, type JSX } from 'react';
import { Button, Select } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQuery, useQueryClient, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { RegistryDefDto, SourceEntityStatus } from '@/api/types';
import { canEditRegistrySyncPolicy, RegistrySyncPolicyModal } from '@/features/sources/RegistrySyncPolicyModal';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { useSession } from '@/shared/session/useSession';
import { KeyAttributeModal, KeyedKinds } from '../KeyAttributeModal';
import { bindSourceEntityRegistry, SourceEntitiesQueryKey } from '../sourceEntityApi';
import { sourceEntityKind, sourceEntityLabel } from '../sourceEntityKind';

/** The setup of one item: the same controls in the table of a connection and on the page of the item. */

/** `Select` does not accept `null` as an option. */
const Unbound = '';

export function useRegistries(enabled = true): UseQueryResult<RegistryDefDto[]> {
  return useQuery({
    queryKey: queryKeys.registries.list(),
    queryFn: () => apiFetch<RegistryDefDto[]>('/api/v1/registries'),
    enabled,
  });
}

export interface RegistryOption {
  readonly value: string;
  readonly label: string;
}

export function useRegistryOptions(registries: readonly RegistryDefDto[] | undefined): RegistryOption[] {
  return useMemo(
    () => [
      { value: Unbound, label: t('sources.registryNone') },
      ...(registries ?? []).map((registry) => {
        const name = localized(registry.nameL10n);

        return { value: String(registry.id), label: name.length > 0 ? name : registry.code };
      }),
    ],
    [registries],
  );
}

/** One change of a registry for all rows: while it runs no other row can start its own. */
export function useBindRegistry() {
  const queryClient = useQueryClient();

  return useMutation({
    // ⚠ The refusal is shown by `ErrorAlert` in render - without `handled` the net would add a toast (L9-01).
    meta: { handled: true },
    mutationFn: ({ id, registryDefId }: { id: number; registryDefId: number | null }) => bindSourceEntityRegistry(id, registryDefId),
    onSuccess: (entity) => {
      void queryClient.invalidateQueries({ queryKey: SourceEntitiesQueryKey });
      notifications.show({
        message: entity.registryDefId === null ? t('sources.registryUnbound') : t('sources.registryBound'),
      });
    },
  });
}

/** The attribute that tells the same element or event between reads. */
export function KeyAttributeCell({ entity, readOnly }: { readonly entity: SourceEntityStatus; readonly readOnly: boolean }): JSX.Element {
  const queryClient = useQueryClient();
  const [open, setOpen] = useState(false);
  const kind = sourceEntityKind(entity);
  if (kind === null || !KeyedKinds.has(kind)) return <span className="ecr-src-muted">—</span>;

  return (
    <span data-entity-key={entity.code}>
      <span className="ecr-src-muted ecr-src-wrap">{entity.keyAttribute ?? t('piflow.keyAttributeByPiId')}</span>
      {!readOnly && (
        <Button
          size="xs"
          variant="subtle"
          onClick={() => setOpen(true)}
          aria-label={`${t('sources.page.change')}: ${t('piflow.keyAttribute')}, ${sourceEntityLabel(entity)}`}
          data-entity-key-edit={entity.code}
        >
          {t('sources.page.change')}
        </Button>
      )}
      {open && (
        <KeyAttributeModal
          entityId={entity.id}
          entityLabel={sourceEntityLabel(entity)}
          current={entity.keyAttribute ?? null}
          onClose={() => setOpen(false)}
          onSaved={() => void queryClient.invalidateQueries({ queryKey: SourceEntitiesQueryKey })}
        />
      )}
    </span>
  );
}

export function RegistryCell({
  entity,
  options,
  disabled,
  bind,
}: {
  readonly entity: SourceEntityStatus;
  readonly options: RegistryOption[];
  readonly disabled: boolean;
  readonly bind: ReturnType<typeof useBindRegistry>;
}): JSX.Element {
  return (
    <Select
      size="xs"
      miw={170}
      maw={320}
      aria-label={`${t('piflow.colRegistry')}: ${sourceEntityLabel(entity)}`}
      data={options}
      value={entity.registryDefId == null ? Unbound : String(entity.registryDefId)}
      disabled={disabled || bind.isPending}
      allowDeselect={false}
      onChange={(value) =>
        bind.mutate({ id: entity.id, registryDefId: value === null || value === Unbound ? null : Number(value) })
      }
      data-entity-registry={entity.code}
    />
  );
}

function policyText(policy: SourceEntityStatus['onMissingInSource']): string {
  switch (policy) {
    case 'Ignore':
      return t('sources.syncPolicyIgnore');
    case 'Deactivate':
      return t('sources.syncPolicyDeactivate');
    default:
      return t('sources.syncPolicyMarkOrphaned');
  }
}

/** What happens to the entry of the registry when its element is gone from the source. */
export function MissingPolicyCell({ entity, readOnly }: { readonly entity: SourceEntityStatus; readonly readOnly: boolean }): JSX.Element {
  const queryClient = useQueryClient();
  const session = useSession();
  const [open, setOpen] = useState(false);
  if (entity.registryDefId == null) {
    return (
      // The reason is in the hint and in the header of the column, not as a text in every row.
      <span className="ecr-src-muted" title={t('piflow.missingPolicyUnbound')} data-entity-missing-unbound={entity.code}>
        —
      </span>
    );
  }

  return (
    <span>
      {policyText(entity.onMissingInSource)}
      {/* The policy is changed only with the right to the data of this registry. */}
      {!readOnly && canEditRegistrySyncPolicy(session.data, entity.registryDefId) && (
        <Button
          size="xs"
          variant="subtle"
          onClick={() => setOpen(true)}
          aria-label={`${t('sources.page.change')}: ${t('piflow.colMissing')}, ${sourceEntityLabel(entity)}`}
          data-entity-sync-policy={entity.code}
        >
          {t('sources.page.change')}
        </Button>
      )}
      {open && (
        <RegistrySyncPolicyModal
          entityId={entity.id}
          entityLabel={sourceEntityLabel(entity)}
          // `GET /api/v1/sources` carries all four fields, so the form starts from what is saved, not from the default.
          current={{
            onMissingInSource: entity.onMissingInSource,
            validFromAttribute: entity.validFromAttribute,
            validToAttribute: entity.validToAttribute,
            validToInclusive: entity.validToInclusive,
          }}
          opened
          onClose={() => setOpen(false)}
          onSaved={() => void queryClient.invalidateQueries({ queryKey: SourceEntitiesQueryKey })}
        />
      )}
    </span>
  );
}
