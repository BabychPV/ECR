import { useEffect, useMemo, useState, type JSX } from 'react';
import { Alert, Checkbox, Group, List, Select, Skeleton, Stack, Table, Text, TextInput, Title } from '@mantine/core';
import { t } from '@/shared/i18n';
import { SourceReadError } from './SourceReadError';
import { PreviewTable } from './PreviewTable';
import { useColumnSource } from './useColumnSource';
import {
  ColumnRoles,
  cellText,
  columnProblems,
  initialColumns,
  withFocus,
  problemText,
  roleLabel,
  type ColumnRole,
  type PickedObject,
  type WizardColumn,
} from './wizardModel';
import { keptRead } from '@/shared/ui/keptRead';

/**
 * Step 2 "Attributes" (screen 3): columns are chosen by a tick, each has an example of a real value, a role and a name in ECR.
 * The "Start" role defines the event month (human decision 11.12), "Changed at" — reading only what changed. Below — 5 rows
 * with the chosen columns.
 */
export function StepColumns({
  dataSourceId,
  picked,
  columns,
  onColumns,
}: {
  readonly dataSourceId: number;
  readonly picked: PickedObject;
  readonly columns: readonly WizardColumn[] | null;
  readonly onColumns: (columns: WizardColumn[]) => void;
}): JSX.Element {
  const source = useColumnSource(dataSourceId, picked);
  const [filter, setFilter] = useState('');
  const [onlyChosen, setOnlyChosen] = useState(false);

  useEffect(() => {
    if (columns === null && source.data !== null) onColumns(initialColumns(withFocus(source.data.columns, picked.focus), source.data.examples));
  }, [columns, source.data, onColumns, picked.focus]);

  const roleOptions = useMemo(() => ColumnRoles.map((role) => ({ value: role, label: roleLabel(role) })), []);

  const { failed } = source;
  const { lost, notice } = keptRead(...(failed === undefined ? [] : [failed]));
  if (failed !== undefined && lost !== null) return <SourceReadError error={failed.error} onRetry={() => void failed.refetch()} />;
  if (columns === null) {
    return (
      <Stack gap="xs" data-wizard-columns-loading="">
        {[0, 1, 2, 3, 4, 5].map((n) => (
          <Skeleton key={n} h={32} />
        ))}
      </Stack>
    );
  }

  const term = filter.trim().toLowerCase();
  const shown = columns
    .map((column, index) => ({ column, index }))
    .filter(({ column }) => (!onlyChosen || column.selected) && (term.length === 0 || column.name.toLowerCase().includes(term)));
  const chosen = columns.filter((column) => column.selected);
  const problems = columnProblems(picked, columns);

  const update = (index: number, patch: Partial<WizardColumn>): void => {
    onColumns(columns.map((column, at) => (at === index ? { ...column, ...patch } : column)));
  };

  const rows = (source.data?.rows ?? []).slice(0, 5).map((row) => chosen.map((column) => row.get(column.name) ?? null));

  return (
    <Stack gap="sm" data-wizard-columns="">
      {notice}
      <Group justify="space-between" wrap="nowrap">
        <Group gap="md" wrap="nowrap">
          <TextInput
            size="xs"
            miw={260}
            aria-label={t('piWizard.filterColumns')}
            placeholder={t('piWizard.filterColumns')}
            value={filter}
            onChange={(event) => setFilter(event.currentTarget.value)}
            data-wizard-columns-filter=""
          />
          <Checkbox
            size="xs"
            label={t('piWizard.onlyChosen')}
            checked={onlyChosen}
            onChange={(event) => setOnlyChosen(event.currentTarget.checked)}
          />
        </Group>
        <Text size="sm" c="dimmed" data-wizard-chosen-count={chosen.length}>
          {t('piWizard.chosenOf', { chosen: chosen.length, total: columns.length })}
        </Text>
      </Group>

      <Table.ScrollContainer minWidth={720} type="native">
        <Table verticalSpacing={6} data-wizard-columns-table="">
          <Table.Thead>
            <Table.Tr>
              <Table.Th w={36} />
              <Table.Th>{t('piWizard.colPiAttribute')}</Table.Th>
              <Table.Th w={140}>{t('piWizard.colType')}</Table.Th>
              <Table.Th>{t('piWizard.colExample')}</Table.Th>
              <Table.Th w={290}>{t('piWizard.colRole')}</Table.Th>
              <Table.Th w={180}>{t('piWizard.colEcrName')}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {shown.map(({ column, index }) => (
              <Table.Tr key={column.name} data-wizard-column={column.name} data-wizard-column-selected={column.selected}>
                <Table.Td>
                  <Checkbox
                    size="xs"
                    aria-label={t('piWizard.readColumn', { column: column.name })}
                    checked={column.selected}
                    onChange={(event) => update(index, { selected: event.currentTarget.checked })}
                  />
                </Table.Td>
                <Table.Td>
                  <Text size="sm" truncate="end" title={column.name}>
                    {column.name}
                  </Text>
                </Table.Td>
                <Table.Td>
                  <Text size="sm" c="dimmed" truncate="end" title={column.dataType ?? ''}>
                    {column.dataType ?? '—'}
                  </Text>
                </Table.Td>
                <Table.Td maw={220}>
                  <Text size="sm" truncate="end" title={column.example ?? ''} c={column.example === null ? 'dimmed' : 'inherit'}>
                    {column.example === null ? '—' : cellText(column.example)}
                  </Text>
                </Table.Td>
                <Table.Td>
                  {column.selected ? (
                    <Select
                      size="xs"
                      aria-label={t('piWizard.roleOf', { column: column.name })}
                      data={roleOptions}
                      title={roleOptions.find((option) => option.value === column.role)?.label}
                      miw={260}
                      value={column.role}
                      allowDeselect={false}
                      onChange={(value) => update(index, { role: (value ?? column.role) as ColumnRole })}
                      comboboxProps={{ withinPortal: true }}
                      data-wizard-role={column.name}
                    />
                  ) : (
                    <Text size="sm" c="dimmed">
                      {t('piWizard.notRead')}
                    </Text>
                  )}
                </Table.Td>
                <Table.Td>
                  {column.selected && (
                    <TextInput
                      size="xs"
                      maxLength={128}
                      aria-label={t('piWizard.ecrNameOf', { column: column.name })}
                      value={column.ecrName}
                      onChange={(event) => update(index, { ecrName: event.currentTarget.value })}
                      data-wizard-ecr-name={column.name}
                    />
                  )}
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Table.ScrollContainer>

      {problems.length > 0 && (
        <Alert color="statusWarning" variant="light" title={t('piWizard.problemsTitle')} data-wizard-problems="">
          <List size="sm">
            {problems.map((problem) => (
              <List.Item key={`${problem.key}:${problem.column ?? ''}`}>{problemText(problem)}</List.Item>
            ))}
          </List>
        </Alert>
      )}

      <Title order={4} size="h5" fw={500}>
        {t('piWizard.previewChosen')}
      </Title>
      {chosen.length === 0 ? (
        <Text size="sm" c="dimmed">
          {t('piWizard.problem.none')}
        </Text>
      ) : (
        <PreviewTable testId="columns" columns={chosen.map((column) => column.ecrName)} rows={rows} maxColumns={10} />
      )}
    </Stack>
  );
}
