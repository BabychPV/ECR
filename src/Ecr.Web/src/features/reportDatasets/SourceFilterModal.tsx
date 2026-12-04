import type { JSX } from 'react';
import { ActionIcon, Button, Card, Group, Modal, Select, Stack, TagsInput, Text, TextInput, Title } from '@mantine/core';
import { t } from '@/shared/i18n';
import { updateSource, type DatasetSourceColumn, type DatasetSourceSpec, type DatasetSpec } from './draftModel';
import { sourceTitle } from './MappingMatrix';

type RowFilter = NonNullable<DatasetSourceSpec['rowFilter']>[number];

/** Операції відбору — той самий перелік, що приймає сервер (`DatasetRowFilterSpec.Ops`). */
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

/** Умова з операцією `op`: «не порожньо» значень не має, «дорівнює» лишає одне. */
function withOp(filter: RowFilter, op: Op): RowFilter {
  const values = filter.values ?? [];
  return op === 'notEmpty' ? { column: filter.column, op } : { column: filter.column, op, values: op === 'eq' ? values.slice(0, 1) : values };
}

/**
 * Які рядки джерела потрапляють у набір: умови за колонками джерела (усі разом, через «і») та, за потреби, перелік
 * версій шаблону. Порожній відбір — усі рядки в межах періоду джерела.
 *
 * ⚠ Значення порівнюються як текст — так їх підставляє генератор вʼюхи; перевірка набору назве колонку, якої в
 * джерелі немає, і умову без значень.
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
  /** Номер джерела, з 1. */
  readonly ordinal: number;
  /** Колонки вʼюхи джерела; `undefined` — ще не приїхали або вʼюхи немає: колонка вводиться текстом. */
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
                <Group gap="xs" align="flex-end" wrap="wrap">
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
                    <ActionIcon
                      variant="subtle"
                      color="statusError"
                      aria-label={t('reportDatasets.filter.remove', { n })}
                      onClick={() => setFilters(filters.filter((_, at) => at !== index))}
                    >
                      <span aria-hidden="true">×</span>
                    </ActionIcon>
                  )}
                </Group>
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
