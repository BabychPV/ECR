import { memo, useMemo, type JSX } from 'react';
import { Alert, Button, Group, MultiSelect, Select, Stack, Text, TextInput } from '@mantine/core';
import { t } from '@/shared/i18n';
import { useJoinColumns, useJoinTargetColumns } from './api';
import type { DatasetColumnSpec, DatasetMapSpec, DatasetSourceColumn, DatasetSourceSpec } from './draftModel';

/** Service values of a source row — the same list the server accepts (`DatasetMapSpec.ServiceValues`). */
const ServiceValues = ['year', 'month', 'periodKey', 'projectCode', 'templateVersion', 'sheetDisplayName', 'rowKey'] as const;

/** Alias of the built-in document header join. */
const HeaderAlias = 'header';

type CellKind = DatasetMapSpec['kind'] | 'None';

function kindLabel(kind: CellKind): string {
  switch (kind) {
    case 'Column':
      return t('reportDatasets.map.kind.column');
    case 'FirstNonEmpty':
      return t('reportDatasets.map.kind.firstNonEmpty');
    case 'Constant':
      return t('reportDatasets.map.kind.constant');
    case 'Service':
      return t('reportDatasets.map.kind.service');
    case 'Empty':
      return t('reportDatasets.map.kind.empty');
    case 'None':
      return t('reportDatasets.map.kind.none');
  }
}

const Kinds: readonly CellKind[] = ['Column', 'FirstNonEmpty', 'Constant', 'Service', 'Empty', 'None'];

function blankOf(kind: DatasetMapSpec['kind'], join: string | null): DatasetMapSpec {
  switch (kind) {
    case 'Column':
      return join === null ? { kind, column: null } : { kind, column: null, join };
    case 'FirstNonEmpty':
      return join === null ? { kind, columns: [] } : { kind, columns: [], join };
    case 'Constant':
      return { kind, value: '' };
    case 'Service':
      return { kind, service: 'periodKey' };
    default:
      return { kind: 'Empty' };
  }
}

/**
 * Editor of one matrix cell: how the dataset column is taken from this source — a source column, the first non-empty of
 * several, a constant, a row service value, deliberately empty or «not set». A change is applied immediately.
 *
 * Join columns (permit, register, document header) are chosen from the join view; while its columns have not arrived or
 * the view does not exist yet, the name is typed as text — the check will name the error. The joins themselves are described by the source panel dialog.
 */
function MappingCellEditorBody({
  column,
  source,
  map,
  sourceColumns,
  readOnly,
  onChange,
}: {
  readonly column: DatasetColumnSpec;
  readonly source: DatasetSourceSpec;
  readonly map: DatasetMapSpec | undefined;
  /** Source view columns; `undefined` — not arrived yet or the view does not exist. */
  readonly sourceColumns: readonly DatasetSourceColumn[] | undefined;
  readonly readOnly: boolean;
  readonly onChange: (next: DatasetMapSpec | null) => void;
}): JSX.Element {
  const kind: CellKind = map?.kind ?? 'None';
  const join = map?.join ?? null;
  const aliases = [...(source.joins ?? []).map((item) => item.alias), HeaderAlias];
  const fromJoin = join !== null && join.length > 0;
  const options = useMemo(
    () =>
      (sourceColumns ?? []).map((item) => ({
        value: item.name,
        label: `${item.name} · ${item.kind}`,
      })),
    [sourceColumns],
  );
  // The view the cell takes from: the source template document header or a described join; without a join no request goes.
  const joinSpec = fromJoin && join !== HeaderAlias ? (source.joins ?? []).find((item) => item.alias === join) : undefined;
  const headerSchema = useJoinColumns(null, fromJoin && join === HeaderAlias ? source.templateCode : '', null);
  const describedSchema = useJoinTargetColumns(joinSpec, source.templateCode);
  const joinSchema = join === HeaderAlias ? headerSchema : describedSchema;
  const joinOptions =
    fromJoin && (join === HeaderAlias || joinSpec !== undefined) && joinSchema.data?.exists === true
      ? joinSchema.data.columns.map((item) => ({
          value: item.name,
          label: `${item.name} · ${item.kind}`,
        }))
      : null;
  const picked = map?.kind === 'Column' && !fromJoin ? (sourceColumns ?? []).find((item) => item.name === map.column) : undefined;
  const kindMismatch = picked !== undefined && picked.kind !== column.kind;

  const withJoin = (next: DatasetMapSpec, alias: string | null): DatasetMapSpec => {
    const { join: _old, ...rest } = next;
    return alias === null ? rest : { ...rest, join: alias };
  };

  return (
    <Stack gap="sm">
      {/* «Clear» stands above the fields: the dropdown lists below open downward and do not cover the button. */}
      {!readOnly && kind !== 'None' && (
        <Group>
          <Button variant="default" size="xs" onClick={() => onChange(null)}>
            {t('reportDatasets.map.clear')}
          </Button>
        </Group>
      )}
      <Select
        label={t('reportDatasets.map.kind')}
        allowDeselect={false}
        readOnly={readOnly}
        data={Kinds.map((value) => ({ value, label: kindLabel(value) }))}
        value={kind}
        onChange={(value) => {
          const next = Kinds.find((item) => item === value) ?? 'None';
          onChange(next === 'None' ? null : blankOf(next, null));
        }}
      />

      {map !== undefined && (map.kind === 'Column' || map.kind === 'FirstNonEmpty') && (
        <Select
          label={t('reportDatasets.map.from')}
          description={t('reportDatasets.map.fromHint')}
          allowDeselect={false}
          readOnly={readOnly}
          data={[
            { value: '', label: t('reportDatasets.map.fromSource') },
            ...aliases.map((alias) => ({
              value: alias,
              label: alias === HeaderAlias ? t('reportDatasets.map.fromHeader') : alias,
            })),
          ]}
          value={join ?? ''}
          onChange={(value) => onChange(withJoin(blankOf(map.kind, null), value === null || value === '' ? null : value))}
        />
      )}

      {map?.kind === 'Column' &&
        (fromJoin && joinOptions !== null ? (
          <Select
            label={t('reportDatasets.map.joinColumn')}
            searchable
            readOnly={readOnly}
            nothingFoundMessage={t('reportDatasets.pick.nothingFound')}
            data={joinOptions}
            value={map.column ?? null}
            onChange={(value) => onChange({ ...map, column: value })}
          />
        ) : fromJoin ? (
          <TextInput
            label={t('reportDatasets.map.joinColumn')}
            readOnly={readOnly}
            value={map.column ?? ''}
            onChange={(event) => onChange({ ...map, column: event.currentTarget.value })}
          />
        ) : (
          <Select
            label={t('reportDatasets.map.column')}
            searchable
            readOnly={readOnly}
            nothingFoundMessage={t('reportDatasets.pick.nothingFound')}
            data={options}
            value={map.column ?? null}
            onChange={(value) => onChange({ ...map, column: value })}
          />
        ))}

      {map?.kind === 'FirstNonEmpty' &&
        (fromJoin && joinOptions !== null ? (
          <MultiSelect
            label={t('reportDatasets.map.joinColumns')}
            description={t('reportDatasets.map.columnsHint')}
            searchable
            readOnly={readOnly}
            nothingFoundMessage={t('reportDatasets.pick.nothingFound')}
            data={joinOptions}
            value={map.columns ?? []}
            onChange={(value) => onChange({ ...map, columns: value })}
          />
        ) : fromJoin ? (
          <TextInput
            label={t('reportDatasets.map.joinColumns')}
            description={t('reportDatasets.map.joinColumnsHint')}
            readOnly={readOnly}
            value={(map.columns ?? []).join(', ')}
            onChange={(event) =>
              onChange({
                ...map,
                columns: event.currentTarget.value
                  .split(',')
                  .map((item) => item.trim())
                  .filter((item) => item.length > 0),
              })
            }
          />
        ) : (
          <MultiSelect
            label={t('reportDatasets.map.columns')}
            description={t('reportDatasets.map.columnsHint')}
            searchable
            readOnly={readOnly}
            nothingFoundMessage={t('reportDatasets.pick.nothingFound')}
            data={options}
            value={map.columns ?? []}
            onChange={(value) => onChange({ ...map, columns: value })}
          />
        ))}

      {map?.kind === 'Constant' && (
        <TextInput
          label={t('reportDatasets.map.value')}
          description={t('reportDatasets.map.valueHint')}
          readOnly={readOnly}
          value={map.value ?? ''}
          onChange={(event) => onChange({ ...map, value: event.currentTarget.value })}
        />
      )}

      {map?.kind === 'Service' && (
        <Select
          label={t('reportDatasets.map.service')}
          allowDeselect={false}
          readOnly={readOnly}
          data={ServiceValues.map((value) => ({ value, label: value }))}
          value={map.service ?? null}
          onChange={(value) => onChange({ ...map, service: value })}
        />
      )}

      {kind === 'None' && (
        <Text size="sm" c="dimmed">
          {t('reportDatasets.map.noneHint')}
        </Text>
      )}

      {kindMismatch && (
        <Alert color="statusWarning">
          {t('reportDatasets.map.kindMismatch', {
            source: picked.kind,
            column: column.kind,
          })}
        </Alert>
      )}

    </Stack>
  );
}

/**
 * ⚠ Input speed. The source column list is hundreds of items, and redrawing it on every key press in
 * a neighbouring page field is expensive. The editor is redrawn only when its own data changed: column, cell,
 * view columns, joins or the source template (the source label and bounds do not affect it).
 */
export const MappingCellEditor = memo(
  MappingCellEditorBody,
  (before, after) =>
    before.column === after.column &&
    before.map === after.map &&
    before.sourceColumns === after.sourceColumns &&
    before.readOnly === after.readOnly &&
    before.onChange === after.onChange &&
    before.source.joins === after.source.joins &&
    before.source.templateCode === after.source.templateCode,
);
