import { useEffect, useMemo, useState, type JSX } from 'react';
import { Button, Checkbox, Group, MultiSelect, Paper, Select, Stack, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { apiFetch } from '@/api/client';
import type { RegistryEntryDto } from '@/api/types';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { fetchRegistries } from '@/features/sources/sourceEventsData';
import { saveTableRowExclusion } from '@/features/templates/tableApi';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { templateColumnTitles, titleText } from '../templateColumnTitles';
import type { TemplateTable } from './ctorModel';

/**
 * ✎ R3 row-active-condition F2 (AC-1): "Rows excluded when" — a template version table rule: the status column (registry
 * columns only), the values at which a row IS COUNTED, "empty status = not counted", "status required". One
 * rule is read by the calculation (legacy methodologies without their own flag), required inputs, Issues and submission. It is changed
 * only in a draft (`canEdit`); a published version shows the rule without editing — a change goes by a new version.
 */
export function RowExclusionEditor({
  templateVersionId,
  sheetCode,
  table,
  canEdit,
}: {
  readonly templateVersionId: number;
  readonly sheetCode: string;
  readonly table: TemplateTable;
  readonly canEdit: boolean;
}): JSX.Element {
  const queryClient = useQueryClient();
  const rule = table.rowExclusion ?? null;
  const lookups = useMemo(
    () => table.columns.filter((c) => c.dataType === 'Lookup' && c.lookupRegistryDefId != null),
    [table.columns],
  );

  const titles = useMemo(
    () => templateColumnTitles(table.columns.map((c) => ({ ...c, header: localized(c.headerL10n) || c.code })), table.headerGroups),
    [table.columns, table.headerGroups],
  );

  const [column, setColumn] = useState<string | null>(rule?.statusColumnCode ?? null);
  const [counted, setCounted] = useState<string[]>((rule?.countedEntryIds ?? []).map(String));
  const [emptyExcluded, setEmptyExcluded] = useState(rule?.emptyIsExcluded ?? true);
  const [statusRequired, setStatusRequired] = useState(rule?.statusRequired ?? false);

  useEffect(() => {
    setColumn(rule?.statusColumnCode ?? null);
    setCounted((rule?.countedEntryIds ?? []).map(String));
    setEmptyExcluded(rule?.emptyIsExcluded ?? true);
    setStatusRequired(rule?.statusRequired ?? false);
  }, [rule]);

  const registryId = lookups.find((c) => c.code === column)?.lookupRegistryDefId ?? null;
  const registries = useQuery({ queryKey: queryKeys.registries.list(), queryFn: fetchRegistries, enabled: registryId !== null });
  const registry = registries.data?.find((r) => r.id === registryId) ?? null;
  const registryCode = registry?.code ?? null;
  // A temporal registry returns entries only for a date (`asOf`, ECR-REQ-0422) — for a template rule we take today (and for
  // a non-temporal one the date does not interfere).
  const asOf = new Date().toISOString().slice(0, 10);
  const entries = useQuery({
    queryKey: [...queryKeys.registries.entries(registryCode ?? ''), asOf] as const,
    queryFn: () => apiFetch<RegistryEntryDto[]>(
      `/api/v1/registries/${encodeURIComponent(registryCode ?? '')}/entries?asOf=${asOf}`,
    ),
    enabled: registryCode !== null,
  });

  const save = useMutation({
    // The refusal is shown right here (ErrorAlert below) - no second, global notification.
    meta: { handled: true },
    mutationFn: (clear: boolean) =>
      saveTableRowExclusion(templateVersionId, sheetCode, table.code, clear
        ? { statusColumnCode: null, countedEntryIds: null, emptyIsExcluded: true, statusRequired: false }
        : { statusColumnCode: column, countedEntryIds: counted.map(Number), emptyIsExcluded: emptyExcluded, statusRequired }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(templateVersionId) });
    },
  });

  const saveLoading = usePendingLoading(save.isPending);

  const dirty =
    column !== (rule?.statusColumnCode ?? null)
    || counted.join(',') !== (rule?.countedEntryIds ?? []).map(String).join(',')
    || emptyExcluded !== (rule?.emptyIsExcluded ?? true)
    || statusRequired !== (rule?.statusRequired ?? false);

  return (
    <Paper withBorder p="sm" mb="sm" data-testid="row-exclusion-editor">
      <Stack gap="xs">
        <Text fw={600}>{t('rowExclusion.title')}</Text>
        <Text size="sm" c="dimmed">{t('rowExclusion.hint')}</Text>
        {lookups.length === 0 ? (
          <Text size="sm">{t('rowExclusion.noLookupColumns')}</Text>
        ) : (
          <>
            <Select
              label={t('rowExclusion.statusColumn')}
              data={lookups.map((c) => ({ value: c.code, label: titleText(titles.get(c.code)) }))}
              value={column}
              onChange={(value) => {
                setColumn(value);
                setCounted([]);
              }}
              clearable
              disabled={!canEdit}
            />
            <MultiSelect
              label={t('rowExclusion.countedValues')}
              data={(entries.data ?? []).map((e) => ({ value: String(e.id), label: e.display || e.code }))}
              value={counted}
              onChange={setCounted}
              disabled={!canEdit || column === null}
              searchable
            />
            <Checkbox
              label={t('rowExclusion.emptyExcluded')}
              checked={emptyExcluded}
              onChange={(e) => setEmptyExcluded(e.currentTarget.checked)}
              disabled={!canEdit || column === null}
            />
            <Checkbox
              label={t('rowExclusion.statusRequired')}
              checked={statusRequired}
              onChange={(e) => setStatusRequired(e.currentTarget.checked)}
              disabled={!canEdit || column === null}
            />
          </>
        )}
        {save.error !== null && <ErrorAlert error={save.error} />}
        {!canEdit && <Text size="xs" c="dimmed">{t('rowExclusion.readOnly')}</Text>}
        {canEdit && (
          <Group gap="xs">
            <Button
              size="xs"
              onClick={() => save.mutate(false)}
              loading={saveLoading}
              disabled={save.isPending || !dirty || column === null || counted.length === 0}
            >
              {t('rowExclusion.save')}
            </Button>
            {rule !== null && (
              <Button size="xs" variant="subtle" color="statusError" onClick={() => save.mutate(true)} loading={saveLoading} disabled={save.isPending}>
                {t('rowExclusion.remove')}
              </Button>
            )}
          </Group>
        )}
      </Stack>
    </Paper>
  );
}
