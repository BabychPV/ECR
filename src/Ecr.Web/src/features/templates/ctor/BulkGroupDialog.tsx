import { useState, type JSX } from 'react';
import { Alert, Button, Group, Modal, Select, Text } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import type { PresentationRevisionResponse, TemplateColumnDto, TemplateHeaderGroupDto } from '@/api/types';
import { localized } from '@/shared/i18n/localized';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';
import { draftsOf, flatten } from '../headerGroupTree';

/** The value of the "— none —" option: Mantine `Select` does not hold an empty string as the chosen value. */
export const NoGroup = 'none';

/** The refusal key "the version look was changed after reading" (`PatchPresentationHandler.StaleRevision`). */
export const StaleRevisionMessageKey = 'err.ECR-TMPL-0409.presentationRevisionConflict';

/** Body of `PATCH …/presentation`: one `HeaderGroupId` change per chosen column. */
export function bulkGroupChanges(
  columns: readonly TemplateColumnDto[],
  groupId: string,
): { entityType: 'ColumnDef'; entityId: number; field: 'HeaderGroupId'; value: string | null }[] {
  return columns.map((column) => ({
    entityType: 'ColumnDef',
    entityId: column.id,
    field: 'HeaderGroupId',
    value: groupId === NoGroup ? null : groupId,
  }));
}

function isStale(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.extensions2?.['messageKey'] === StaleRevisionMessageKey;
}

/**
 * "Edit selected…" of the Columns tab (PERMITES §3 plan, mockup `?dialog=edit-selected`, KIT §6.5.1): assign the
 * chosen columns a heading group or remove it. The human decision of 10.11 — **all or nothing**: ONE
 * `PATCH …/presentation` for all columns with `expectedPresentationRevision`; the server applies everything or nothing.
 *
 * ⚠ Refusals are shown IN the dialog, the dialog stays open: 409 (the look was changed from another tab) —
 * the structure is re-read, the person sees the fresh groups and applies again; `ECR-TMPL-4229` (a non-consecutive group) —
 * the server text.
 */
export function BulkGroupDialog({
  templateVersionId,
  presentationRevision,
  columns,
  headerGroups,
  opened,
  onClose,
  onApplied,
}: {
  readonly templateVersionId: number;
  readonly presentationRevision: number;
  readonly columns: readonly TemplateColumnDto[];
  readonly headerGroups: readonly TemplateHeaderGroupDto[] | undefined;
  readonly opened: boolean;
  readonly onClose: () => void;
  /** Success: the page clears the selection. */
  readonly onApplied: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [groupId, setGroupId] = useState<string | null>(null);
  const [stale, setStale] = useState(false);

  const groupIds = new Set(columns.map((column) => column.headerGroupId ?? null));
  const mixed = groupIds.size > 1;
  const current = groupIds.size === 1 ? [...groupIds][0] : null;
  // The field shows the common group of the chosen ones; different groups — empty until the person chooses.
  const value = groupId ?? (mixed ? null : current == null ? NoGroup : String(current));
  // ⛔ Nothing changed — the button is disabled: a patch of "the same group" would write an audit of changes that did not happen.
  const unchanged = !mixed && value === (current == null ? NoGroup : String(current));

  const options = [
    { value: NoGroup, label: t('columns.bulkNoGroup') },
    ...flatten(draftsOf(headerGroups)).map(({ group, depth }) => ({
      value: String(headerGroups?.find((item) => item.code === group.code)?.id ?? ''),
      label: `${'— '.repeat(depth - 1)}${localized({ values: group.label }) || group.code}`,
    })),
  ];

  function close(): void {
    setGroupId(null);
    setStale(false);
    patch.reset();
    onClose();
  }

  const patch = useMutation({
    mutationFn: (target: string) =>
      apiFetch<PresentationRevisionResponse>(
        `/api/v1/template-versions/${String(templateVersionId)}/presentation?expectedPresentationRevision=${String(presentationRevision)}`,
        { method: 'PATCH', body: JSON.stringify(bulkGroupChanges(columns, target)) },
      ),
    onSuccess: async (result) => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(templateVersionId) });
      showDone(t('columns.bulkDone', { count: columns.length, revision: result.presentationRevision }));
      onApplied();
      close();
    },
    onError: async (error) => {
      if (isStale(error)) {
        setStale(true);
        // Re-read the structure: the new revision and other people's group changes must be visible before a retry.
        await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(templateVersionId) });
      } else {
        setStale(false);
      }
    },
  });

  // ФВ-14.26: спінер не з першого кадру — пороги `useDurationIndicator`.
  const applyLoading = usePendingLoading(patch.isPending);
  const names = columns.map((column) => localized(column.headerL10n) || column.code).join(', ');

  return (
    <Modal opened={opened} onClose={close} title={t('columns.bulkTitle', { count: columns.length })}>
      <Text size="sm">{t('columns.bulkAppliesTo', { names })}</Text>
      {mixed && (
        <Text size="xs" c="dimmed" mt="xs">
          {t('columns.bulkMixed')}
        </Text>
      )}

      {patch.isError &&
        (stale ? (
          <Alert color="statusError" mt="sm" role="alert" data-bulk-error="stale">
            {t('columns.bulkStale')}
          </Alert>
        ) : (
          <div data-bulk-error="server">
            <ErrorAlert error={patch.error} />
          </div>
        ))}

      <Select
        mt="sm"
        label={t('colgroups.field')}
        description={t('colgroups.fieldHint')}
        data={options}
        allowDeselect={false}
        value={value}
        onChange={(next) => setGroupId(next)}
      />

      <Group justify="flex-end" mt="md">
        <Button variant="default" onClick={close}>
          {t('common.cancel')}
        </Button>
        <Button
          disabled={value === null || unchanged || columns.length === 0}
          loading={applyLoading}
          onClick={() => {
            // ⛔ B149: the spinner — only after 100 ms, and while the `PATCH` is flying or the version is re-read, the button is active:
            // a second click sent the same `PATCH` with the old revision and got 409 after its own success.
            if (!opened || value === null || patch.isPending) return;
            patch.mutate(value);
          }}
        >
          {t('columns.bulkApply')}
        </Button>
      </Group>
    </Modal>
  );
}
