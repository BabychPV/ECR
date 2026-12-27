import type { JSX } from 'react';
import { ActionIcon, Button, Card, Group, Modal, Select, Stack, TagsInput, Text, TextInput, Title } from '@mantine/core';
import { t } from '@/shared/i18n';
import { FieldRow, FieldRowActions } from '@/shared/ui/FieldRow';
import { updateSource, type DatasetSourceColumn, type DatasetSourceSpec, type DatasetSpec } from './draftModel';
import { sourceTitle } from './MappingMatrix';

type RowFilter = NonNullable<DatasetSourceSpec['rowFilter']>[number];

/** Filter operations — the same list the server accepts (`DatasetRowFilterSpec.Ops`). */
const Ops = ['eq', 'in', 'notEmpty'] as const;
type Op = (typeof Ops)[number];

function opLabel(op: Op): string {
  switch (op) {
    case 'eq':
      return t('reportDatasets.filter.op.eq');
    case 'in':
      return t('reportDatasets.filter.op.in');
    case 'notEmpty':
      return t('reportDatasets.filter.op.notEmpty');
  }
}

function opOf(filter: RowFilter): Op {
  return Ops.find((op) => op === filter.op) ?? 'eq';
}

/** A condition with operation `op`: «not empty» has no values, «equals» keeps one. */
function withOp(filter: RowFilter, op: Op): RowFilter {
  const values = filter.values ?? [];
  return op === 'notEmpty' ? { column: filter.column, op } : { column: filter.column, op, values: op === 'eq' ? values.slice(0, 1) : values };
}

/**
 * Which source rows get into the dataset: conditions by source columns (all together, joined by «and») and, if needed, a list of
 * template versions. An empty filter — all rows within the source period.
 *
 * ⚠ Values are compared as text — that is how the view generator substitutes them; the dataset check will name a column that is not in
 * the source and a condition without values.
 */
export function SourceFilterModal({
  opened,
  spec,
  ordinal,
  sourceColumns,
  readOnly,
  onClose,
  onChange,
}: {
  readonly opened: boolean;
  readonly spec: DatasetSpec;
  /** Source number, from 1. */
  readonly ordinal: number;
  /** Source view columns; `undefined` — not arrived yet or the view does not exist: the column is typed as text. */
  readonly sourceColumns: readonly DatasetSourceColumn[] | undefined;
  readonly readOnly: boolean;
  readonly onClose: () => void;
  readonly onChange: (next: DatasetSpec) => void;
}): JSX.Element {
  const source = spec.sources[ordinal - 1];
  const filters = source?.rowFilter ?? [];
  const versions = source?.templateVersions ?? [];
  const options = (sourceColumns ?? []).map((item) => ({ value: item.name, label: `${item.name} · ${item.kind}` }));

  const setFilters = (next: readonly RowFilter[]): void => {
    onChange(updateSource(spec, ordinal, { rowFilter: next.length === 0 ? null : [...next] }));
  };
  const patch = (index: number, next: RowFilter): void => {
    setFilters(filters.map((filter, at) => (at === index ? next : filter)));
  };

  return (
    <Modal opened={opened} onClose={onClose} size="lg" title={t('reportDatasets.filter.title', { source: sourceTitle(spec, ordinal) })}>
      <Stack gap="md">
        <Text size="sm" c="dimmed">
          {t('reportDatasets.filter.lead')}
        </Text>

        <Stack gap="xs">
          <Title order={3} size="h5">
            {t('reportDatasets.filter.rows')}
          </Title>
          {filters.length === 0 && <Text size="sm">{t('reportDatasets.filter.none')}</Text>}
          {filters.map((filter, index) => {
            const op = opOf(filter);
            const n = index + 1;
            return (
              <Card key={index} withBorder padding="xs" data-dataset-row-filter="">
                <FieldRow>
                  {sourceColumns === undefined ? (
                    <TextInput
                      size="xs"
                      miw={170}
                      label={t('reportDatasets.filter.columnOf', { n })}
                      readOnly={readOnly}
                      value={filter.column}
                      onChange={(event) => patch(index, { ...filter, column: event.currentTarget.value })}
                    />
                  ) : (
                    <Select
                      size="xs"
                      miw={170}
                      label={t('reportDatasets.filter.columnOf', { n })}
                      searchable
                      allowDeselect={false}
                      readOnly={readOnly}
                      nothingFoundMessage={t('reportDatasets.pick.nothingFound')}
                      data={options}
                      value={filter.column.length === 0 ? null : filter.column}
                      error={
                        filter.column.length > 0 && !sourceColumns.some((item) => item.name === filter.column)
                          ? t('reportDatasets.filter.columnMissing')
                          : undefined
                      }
                      onChange={(value) => patch(index, { ...filter, column: value ?? '' })}
                    />
                  )}
                  <Select
                    size="xs"
                    miw={140}
                    label={t('reportDatasets.filter.opOf', { n })}
                    allowDeselect={false}
                    readOnly={readOnly}
                    data={Ops.map((value) => ({ value, label: opLabel(value) }))}
                    value={op}
                    onChange={(value) => patch(index, withOp(filter, Ops.find((item) => item === value) ?? 'eq'))}
                  />
                  {op === 'eq' && (
                    <TextInput
                      size="xs"
                      miw={170}
                      label={t('reportDatasets.filter.valueOf', { n })}
                      readOnly={readOnly}
                      value={filter.values?.[0] ?? ''}
                      onChange={(event) => {
                        const text = event.currentTarget.value;
                        patch(index, { ...filter, values: text.length === 0 ? [] : [text] });
                      }}
                    />
                  )}
                  {op === 'in' && (
                    <TagsInput
                      size="xs"
                      miw={260}
                      label={t('reportDatasets.filter.valuesOf', { n })}
                      description={t('reportDatasets.filter.valuesHint')}
                      readOnly={readOnly}
                      value={[...(filter.values ?? [])]}
                      onChange={(values) => patch(index, { ...filter, values })}
                    />
                  )}
                  {!readOnly && (
                    <FieldRowActions size="xs">
                      <ActionIcon
                        variant="subtle"
                        color="statusError"
                        aria-label={t('reportDatasets.filter.remove', { n })}
                        onClick={() => setFilters(filters.filter((_, at) => at !== index))}
                      >
                        <span aria-hidden="true">×</span>
                      </ActionIcon>
                    </FieldRowActions>
                  )}
                </FieldRow>
              </Card>
            );
          })}
          {!readOnly && (
            <Group>
              <Button size="xs" variant="default" onClick={() => setFilters([...filters, { column: '', op: 'eq', values: [] }])}>
                {t('reportDatasets.filter.add')}
              </Button>
            </Group>
          )}
        </Stack>

        <TagsInput
          label={t('reportDatasets.filter.versions')}
          description={t('reportDatasets.filter.versionsHint')}
          readOnly={readOnly}
          value={[...versions]}
          onChange={(values) => onChange(updateSource(spec, ordinal, { templateVersions: values.length === 0 ? null : values }))}
        />

        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>
            {t('reportDatasets.filter.close')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
