import { useEffect, useRef, useState, type JSX } from 'react';
import { Link } from 'react-router-dom';
import { Alert, Anchor, Badge, Button, Checkbox, Group, Select, Stack, Table, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { AggregationKind, SourceEntityStatus } from '@/api/types';
import { SourceEntitiesQueryKey } from '@/features/integration/sourceEntityApi';
import { fetchRawTags } from '@/features/piData/api';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { FormModal } from '@/shared/ui/FormModal';
import { showApiError, showDone } from '@/shared/ui/notify';
import {
  createCellBindings,
  deactivateCellBinding,
  fetchCellBindingSupport,
  updateCellBinding,
  type CellWindow,
  type CreateCellBindingsRequest,
} from './bindingApi';
import { checkRow, createRequestOf, localConflicts, targetColumns, type BindingTarget, type RowCheck } from './bindingModel';
import { cellBindingKeys } from './bindingQueries';
import { CalendarWindow } from './windowPresets';
import { WindowEditor } from './WindowEditor';
import { usePendingLoading } from '@/features/common/usePendingLoading';

/** Eight kinds of aggregation — exactly the contract's `AggregationKind`. */
export const AggregationKinds: readonly AggregationKind[] = [
  'Sum',
  'Avg',
  'Min',
  'Max',
  'Last',
  'First',
  'TimeWeightedAvg',
  'TimeIntegral',
];

/** Sources page — the «Add PI data» wizard creates a new tag there (the wizard is not embedded here). */
export const NewTagHref = '/admin/sources';

export interface BindingModalProps {
  readonly target: BindingTarget;
  readonly opened: boolean;
  readonly onClose: () => void;
  /** ✎ D-603: a binding was created, changed or removed — e.g. the document grid rereads the slice («PI» mark). */
  readonly onSaved?: (() => void) | undefined;
}

/**
 * ✎ D-603 step 8: the «Bind to PI…» dialog — source (existing entity and tag), aggregation and row shape, cell window
 * with year bounds, «apply to M1..M12 of the row». A new binding: first a dry run (`dryRun`) with per-month
 * refusals, then confirmation — one `POST` per row. An existing one: `PUT` with `rowVersion` and «Remove binding» (`DELETE`).
 *
 * ⚠ Lazy chunk (`useBindingModal`): neither the builder nor the grid carries this code until the dialog is opened.
 */
export function BindingModal({ target, opened, onClose, onSaved }: BindingModalProps): JSX.Element {
  const editing = target.binding ?? null;
  const queryClient = useQueryClient();

  const [entityId, setEntityId] = useState<number | null>(editing?.sourceEntityId ?? target.initialSource?.sourceEntityId ?? null);
  const [field, setField] = useState<string | null>(editing?.sourceField ?? target.initialSource?.sourceField ?? null);
  const [aggregation, setAggregation] = useState<AggregationKind>(editing?.aggregation ?? 'Sum');
  const [isStep, setIsStep] = useState<boolean>(editing?.isStep ?? false);
  const [allowManual, setAllowManual] = useState<boolean>(editing?.allowManualOverride ?? true);
  const [window, setWindow] = useState<CellWindow>(editing?.window ?? CalendarWindow);
  const [applyToRow, setApplyToRow] = useState<boolean>(true);
  const [check, setCheck] = useState<RowCheck | null>(null);
  const [confirmRemove, setConfirmRemove] = useState(false);

  /** Any form change makes the previous check stale. */
  const edit = <T,>(set: (value: T) => void) => (value: T): void => {
    set(value);
    setCheck(null);
  };

  const columns = targetColumns(target, applyToRow);
  const rowName = target.rowLabel ?? target.rowKey;
  const column = editing === null ? null : (target.monthColumns.find((c) => c.id === editing.columnDefId)?.code ?? editing.columnCode);

  // ✎ integ-pi-binding-next AC-2: in edit mode too — the entity name instead of the id (the same cache as the entity picker).
  const entities = useQuery({
    queryKey: SourceEntitiesQueryKey,
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
    enabled: opened,
  });
  // ✎ integ-pi-binding-next AC-1: a Q-17 table — the explanation BEFORE the form is filled (the document grid opens the dialog itself).
  const support = useQuery({
    queryKey: cellBindingKeys.support(target.tableDefId),
    queryFn: () => fetchCellBindingSupport(target.tableDefId),
    enabled: opened && editing === null,
  });
  const notSupported = editing === null && support.data !== undefined && !support.data.bindable ? support.data : null;
  const editingEntity =
    editing === null ? null : ((entities.data ?? []).find((e) => e.id === editing.sourceEntityId) ?? null);
  const tags = useQuery({
    queryKey: ['cell-bindings', 'tags', entityId] as const,
    queryFn: () => fetchRawTags(entityId as number),
    enabled: opened && editing === null && entityId !== null,
  });

  const base: Omit<CreateCellBindingsRequest, 'columnDefIds' | 'dryRun'> | null =
    entityId === null || field === null || field.length === 0
      ? null
      : {
          rowKey: target.rowKey,
          sourceEntityId: entityId,
          sourceField: field,
          aggregation,
          isStep,
          allowManualOverride: allowManual,
          window,
        };

  const invalidate = (): void => {
    void queryClient.invalidateQueries({ queryKey: cellBindingKeys.table(target.tableDefId) });
    onSaved?.();
  };

  const checkMutation = useMutation({
    mutationFn: (request: Omit<CreateCellBindingsRequest, 'columnDefIds' | 'dryRun'>) =>
      checkRow(request, columns, localConflicts(target, columns)),
    onSuccess: setCheck,
    onError: showApiError,
  });

  const createMutation = useMutation({
    mutationFn: (request: CreateCellBindingsRequest) => createCellBindings(request),
    onSuccess: (result) => {
      showDone(t('piBinding.created', { count: result.bindings.length }));
      invalidate();
      onClose();
    },
    onError: (error) => {
      // Between the check and the write someone took the month — the check must be repeated.
      setCheck(null);
      showApiError(error);
    },
  });

  const updateMutation = useMutation({
    mutationFn: () =>
      updateCellBinding(editing!.id, {
        aggregation,
        isStep,
        allowManualOverride: allowManual,
        rowVersion: editing!.rowVersion.length > 0 ? editing!.rowVersion : null,
        window,
      }),
    onSuccess: () => {
      showDone(t('piBinding.saved'));
      invalidate();
      onClose();
    },
    onError: showApiError,
  });

  const removeMutation = useMutation({
    mutationFn: () => deactivateCellBinding(editing!.id),
    onSuccess: () => {
      showDone(t('piBinding.removed'));
      setConfirmRemove(false);
      invalidate();
      onClose();
    },
    onError: showApiError,
  });

  const checkLoading = usePendingLoading(checkMutation.isPending);
  const createLoading = usePendingLoading(createMutation.isPending);
  const updateLoading = usePendingLoading(updateMutation.isPending);
  const busy = checkMutation.isPending || createMutation.isPending || updateMutation.isPending || removeMutation.isPending;

  const entityOptions = (entities.data ?? [])
    .filter((e) => e.isActive)
    .map((e) => ({ value: String(e.id), label: `${e.displayName ?? e.code} · ${e.dataSourceCode}` }));
  const tagOptions = (tags.data?.tags ?? []).map((tag) => ({
    value: tag.sourcePath,
    label: tag.sourceUnitCode === null ? tag.sourcePath : `${tag.sourcePath} (${tag.sourceUnitCode})`,
  }));
  // A tag passed from outside (grid, reopening) stays visible even if it is not yet in the list.
  if (field !== null && field.length > 0 && !tagOptions.some((o) => o.value === field)) {
    tagOptions.unshift({ value: field, label: field });
  }

  const title =
    editing === null
      ? t('piBinding.modal.titleCreate', { row: rowName })
      : t('piBinding.modal.titleEdit', { row: rowName, column: column ?? '' });

  return (
    <>
      <FormModal opened={opened} onClose={onClose} title={title} size="lg" guard={false}>
        <Stack gap="sm" data-testid="binding-modal">
          {notSupported === null && (
            <Alert color="statusInfo" role="note" data-testid="binding-scope">
              {t('piBinding.scopeAllDocuments')}
            </Alert>
          )}
          {notSupported !== null ? (
            <Alert color="statusWarning" role="status" data-testid="binding-not-supported">
              {t('piBinding.routedTable', { table: notSupported.table })}
            </Alert>
          ) : editing === null ? (
            <>
              <Select
                label={t('piBinding.source.entity')}
                data={entityOptions}
                value={entityId === null ? null : String(entityId)}
                onChange={edit((value: string | null) => {
                  setEntityId(value === null ? null : Number(value));
                  setField(null);
                })}
                searchable
                nothingFoundMessage={t('piBinding.source.entityEmpty')}
                disabled={busy}
              />
              <Select
                label={t('piBinding.source.field')}
                data={tagOptions}
                value={field}
                onChange={edit(setField)}
                searchable
                nothingFoundMessage={t('piBinding.source.fieldEmpty')}
                disabled={busy || entityId === null}
              />
              <Text size="xs" c="dimmed">
                {t('piBinding.source.newTagHint')}{' '}
                <Anchor component={Link} to={NewTagHref} size="xs" data-testid="binding-new-tag">
                  {t('piBinding.source.newTag')}
                </Anchor>
              </Text>
            </>
          ) : (
            <Text size="sm" data-testid="binding-source">
              {t('piBinding.source.bound', {
                field: editing.sourceField,
                entity:
                  editingEntity === null
                    ? String(editing.sourceEntityId)
                    : `${editingEntity.displayName ?? editingEntity.code} · ${editingEntity.dataSourceCode}`,
              })}
            </Text>
          )}

          {notSupported === null && (
            <>
          <Select
            label={t('piBinding.aggregation')}
            data={AggregationKinds.map((value) => ({ value, label: value }))}
            value={aggregation}
            onChange={edit((value: string | null) => {
              if (value !== null) setAggregation(value as AggregationKind);
            })}
            allowDeselect={false}
            disabled={busy}
          />
          <Group gap="lg">
            <Checkbox
              label={t('piBinding.isStep')}
              checked={isStep}
              onChange={(event) => edit(setIsStep)(event.currentTarget.checked)}
              disabled={busy}
            />
            <Checkbox
              label={t('piBinding.allowManual')}
              checked={allowManual}
              onChange={(event) => edit(setAllowManual)(event.currentTarget.checked)}
              disabled={busy}
            />
          </Group>

          <WindowEditor
            value={window}
            onChange={edit(setWindow)}
            tableDefId={target.tableDefId}
            disabled={busy}
            // ✎ integ-pi-binding-next AC-2: editing ONE cell — the boundaries of its month only, not the table of all 12.
            months={editing?.monthNumber == null ? undefined : [editing.monthNumber]}
          />

          {editing === null && (
            <>
              {target.columnDefId != null && (
                <Checkbox
                  label={t('piBinding.applyToRow')}
                  checked={applyToRow}
                  onChange={(event) => edit(setApplyToRow)(event.currentTarget.checked)}
                  disabled={busy}
                  data-testid="binding-apply-row"
                />
              )}
              <Text size="xs" c="dimmed">
                {t('piBinding.checkHint')}
              </Text>
              {check !== null && <CheckResult check={check} target={target} />}
            </>
          )}
            </>
          )}

          <Group justify="space-between" mt="sm">
            <div>
              {editing !== null && (
                <Button variant="subtle" color="statusError" onClick={() => setConfirmRemove(true)} disabled={busy}>
                  {t('piBinding.remove')}
                </Button>
              )}
            </div>
            <Group gap="xs">
              <Button variant="default" onClick={onClose} disabled={busy}>
                {t('common.cancel')}
              </Button>
              {notSupported !== null ? null : editing === null ? (
                <>
                  <Button
                    variant="default"
                    onClick={() => base !== null && checkMutation.mutate(base)}
                    loading={checkLoading}
                    disabled={base === null || busy}
                    data-testid="binding-check"
                  >
                    {t('piBinding.check')}
                  </Button>
                  <Button
                    onClick={() => base !== null && check !== null && createMutation.mutate(createRequestOf(base, check.ok))}
                    loading={createLoading}
                    disabled={base === null || check === null || check.ok.length === 0 || busy}
                    data-testid="binding-confirm"
                  >
                    {t('piBinding.confirmCreate', { count: check?.ok.length ?? 0 })}
                  </Button>
                </>
              ) : (
                <Button onClick={() => updateMutation.mutate()} loading={updateLoading} disabled={busy}>
                  {t('piBinding.save')}
                </Button>
              )}
            </Group>
          </Group>
        </Stack>
      </FormModal>

      {editing !== null && (
        <ConfirmModal
          opened={confirmRemove}
          title={t('piBinding.removeTitle', { row: rowName, column: column ?? '' })}
          consequences={[t('piBinding.removeConsequence')]}
          verb={t('piBinding.remove')}
          isPending={removeMutation.isPending}
          onConfirm={() => removeMutation.mutate()}
          onClose={() => setConfirmRemove(false)}
        />
      )}
    </>
  );
}

/** Dry-run summary: a row per month — «will be bound» or a refusal with the server text. */
function CheckResult({ check, target }: { readonly check: RowCheck; readonly target: BindingTarget }): JSX.Element {
  // ✎ integ-pi-binding-next AC-2 (tester b88, 1366×768): the result appears below the window table, off screen —
  // scroll to it and focus it, so "will be bound" and the confirm button are visible without a manual scroll.
  const ref = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const node = ref.current;
    if (node === null) return;
    if (typeof node.scrollIntoView === 'function') node.scrollIntoView({ block: 'start', behavior: 'smooth' });
    node.focus({ preventScroll: true });
  }, [check]);
  const months = target.monthColumns.filter((c) => check.ok.some((o) => o.id === c.id) || check.conflicts.has(c.id));
  const fieldMap = check.result?.fieldMap ?? null;

  return (
    <Stack gap="xs" data-testid="binding-check-result" ref={ref} tabIndex={-1} aria-live="polite">
      {check.error !== null && <ErrorAlert error={check.error} />}
      {months.length > 0 && (
        <Table withTableBorder>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('piBinding.col.month')}</Table.Th>
              <Table.Th>{t('piBinding.col.column')}</Table.Th>
              <Table.Th>{t('piBinding.col.status')}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {months.map((c) => {
              const conflict = check.conflicts.get(c.id);

              return (
                <Table.Tr key={c.id} data-month={c.monthNumber ?? ''} data-conflict={conflict?.messageKey ?? ''}>
                  <Table.Td>{c.monthNumber === null ? '—' : `M${String(c.monthNumber)}`}</Table.Td>
                  <Table.Td ff="monospace">{c.code}</Table.Td>
                  <Table.Td>
                    {conflict === undefined ? (
                      <Badge color="statusSuccess" variant="light">
                        {t('piBinding.month.ok')}
                      </Badge>
                    ) : (
                      <Text size="sm" c="statusError">
                        {conflict.text}
                      </Text>
                    )}
                  </Table.Td>
                </Table.Tr>
              );
            })}
          </Table.Tbody>
        </Table>
      )}
      {check.error === null && check.ok.length === 0 && (
        <Alert color="statusWarning" role="status">
          {t('piBinding.nothingToBind')}
        </Alert>
      )}
      {check.result !== null && check.result.manualCells > 0 && (
        <Alert color="statusInfo" role="status" data-testid="binding-manual-cells">
          {t('piBinding.manualCellsStay', { count: check.result.manualCells })}
        </Alert>
      )}
      {fieldMap?.created === true && (
        <Text size="xs" c="dimmed">
          {t('piBinding.fieldMapCreated')}
        </Text>
      )}
      {fieldMap !== null && !fieldMap.isActive && (
        <Alert color="statusWarning" role="status">
          {t('piBinding.fieldMapPaused')}
        </Alert>
      )}
    </Stack>
  );
}
