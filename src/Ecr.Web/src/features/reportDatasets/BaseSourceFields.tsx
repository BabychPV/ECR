import type { JSX } from 'react';
import { Autocomplete, Select, SimpleGrid } from '@mantine/core';
import { DateField } from '@/features/permits/permit/DateField';
import { t } from '@/shared/i18n';
import type { DatasetBase, DatasetSourceShape } from './draftModel';
import { GasLevels, gasLevelText } from './sourceBase';
import { permitTableOptions, useJoinTargetLists, type JoinTargetOption } from './joinTargets';

/** Labels of what is still not said about a source that starts from a permit, its table, a registry or the gas composition (the rule of `ReportDatasetBase.Check`). */
export function baseMissing(shape: DatasetSourceShape, base: DatasetBase): string[] {
  const needed: string[] = [];
  const empty = (text: string | null | undefined): boolean => (text ?? '').trim() === '';
  if (shape === 'Registry') {
    if (empty(base.registry)) needed.push(t('reportDatasets.joins.registry'));
  } else if (shape === 'GasComposition') {
    if (base.gasLevel === null || base.gasLevel === undefined) needed.push(t('reportDatasets.base.gasLevel'));
  } else {
    if (empty(base.permitType)) needed.push(t('reportDatasets.joins.permitType'));
    if (shape === 'PermitTable' && empty(base.table)) needed.push(t('reportDatasets.joins.table'));
  }

  if (base.drafts === null || base.drafts === undefined) needed.push(t('reportDatasets.base.drafts'));
  if (base.notInForce === null || base.notInForce === undefined) needed.push(t('reportDatasets.base.notInForce'));
  const day = base.inForce ?? null;
  if (day === null && base.notInForce === 'LeaveOut') needed.push(t('reportDatasets.base.day'));
  if (day !== null && day !== 'Today' && empty(base.inForceFrom)) needed.push(day === 'Date' ? t('reportDatasets.base.date') : t('reportDatasets.base.from'));
  if (day === 'Range' && (empty(base.inForceTo) || isReversed(base))) needed.push(t('reportDatasets.base.to'));
  return needed;
}

function isReversed(base: DatasetBase): boolean {
  return base.inForce === 'Range' && (base.inForceFrom ?? '') !== '' && (base.inForceTo ?? '') !== '' && String(base.inForceFrom) > String(base.inForceTo);
}

function optionText(options: readonly JoinTargetOption[], code: string): string {
  const name = options.find((item) => item.code === code)?.name ?? '';
  return name.length > 0 && name !== code ? `${code} · ${name}` : code;
}

/**
 * What a source starts from when it is not a table of a document: the codes, and the two answers a report cannot guess - what to do with
 * drafts and with rows that are not in force, and on which day. The codes are hints, not restrictions, as in the joins.
 */
export function BaseSourceFields({
  shape,
  base,
  readOnly = false,
  onChange,
}: {
  readonly shape: DatasetSourceShape;
  readonly base: DatasetBase;
  readonly readOnly?: boolean;
  readonly onChange: (next: DatasetBase) => void;
}): JSX.Element {
  const lists = useJoinTargetLists(!readOnly);
  const tables = permitTableOptions(lists, base.permitType ?? '');
  const day = base.inForce ?? null;
  const answers = [
    { value: 'LeaveOut', label: t('reportDatasets.base.leaveOut') },
    { value: 'Show', label: t('reportDatasets.base.show') },
  ];
  const answer = (value: string | null): 'LeaveOut' | 'Show' | null => (value === 'LeaveOut' || value === 'Show' ? value : null);

  return (
    <SimpleGrid cols={{ base: 1, sm: 2 }} spacing="sm">
      {shape === 'GasComposition' ? (
        <Select
          label={t('reportDatasets.base.gasLevel')}
          placeholder={t('reportDatasets.base.choose')}
          readOnly={readOnly}
          allowDeselect={false}
          data={GasLevels.map((level) => ({ value: level, label: gasLevelText(level) }))}
          value={base.gasLevel ?? null}
          onChange={(value) => onChange({ ...base, gasLevel: GasLevels.find((level) => level === value) ?? null })}
        />
      ) : shape === 'Registry' ? (
        <Autocomplete
          label={t('reportDatasets.joins.registry')}
          readOnly={readOnly}
          data={lists.registries.map((item) => item.code)}
          renderOption={({ option }) => optionText(lists.registries, option.value)}
          value={base.registry ?? ''}
          onChange={(registry) => onChange({ ...base, registry })}
        />
      ) : (
        <Autocomplete
          label={t('reportDatasets.joins.permitType')}
          readOnly={readOnly}
          data={lists.permitTypes.map((item) => item.code)}
          renderOption={({ option }) => optionText(lists.permitTypes, option.value)}
          value={base.permitType ?? ''}
          onChange={(permitType) => onChange({ ...base, permitType })}
        />
      )}
      {shape === 'PermitTable' && (
        <Autocomplete
          label={t('reportDatasets.joins.table')}
          readOnly={readOnly}
          data={tables.map((item) => item.code)}
          renderOption={({ option }) => optionText(tables, option.value)}
          value={base.table ?? ''}
          onChange={(table) => onChange({ ...base, table })}
        />
      )}
      <Select
        label={t('reportDatasets.base.drafts')}
        description={shape === 'PermitTable' ? t('reportDatasets.base.ofPermitToo') : undefined}
        inputWrapperOrder={['label', 'input', 'description', 'error']}
        placeholder={t('reportDatasets.base.choose')}
        readOnly={readOnly}
        allowDeselect={false}
        data={answers}
        value={base.drafts ?? null}
        onChange={(value) => onChange({ ...base, drafts: answer(value) })}
      />
      <Select
        label={t('reportDatasets.base.notInForce')}
        description={shape === 'PermitTable' ? t('reportDatasets.base.ofPermitToo') : undefined}
        inputWrapperOrder={['label', 'input', 'description', 'error']}
        placeholder={t('reportDatasets.base.choose')}
        readOnly={readOnly}
        allowDeselect={false}
        data={answers}
        value={base.notInForce ?? null}
        onChange={(value) => onChange({ ...base, notInForce: answer(value) })}
      />
      <Select
        label={t('reportDatasets.base.day')}
        placeholder={base.notInForce === 'Show' ? t('reportDatasets.base.today') : t('reportDatasets.base.choose')}
        readOnly={readOnly}
        clearable={!readOnly && base.notInForce === 'Show'}
        allowDeselect={false}
        data={[
          { value: 'Today', label: t('reportDatasets.base.today') },
          { value: 'Date', label: t('reportDatasets.base.onDate') },
          { value: 'Range', label: t('reportDatasets.base.inRange') },
        ]}
        value={day}
        onChange={(value) => {
          const next = value === 'Today' || value === 'Date' || value === 'Range' ? value : null;
          // A day that is no longer asked about must not stay in the description unseen.
          onChange({
            ...base,
            inForce: next,
            inForceFrom: next === 'Date' || next === 'Range' ? (base.inForceFrom ?? null) : null,
            inForceTo: next === 'Range' ? (base.inForceTo ?? null) : null,
          });
        }}
      />
      {(day === 'Date' || day === 'Range') && (
        <DateField
          label={day === 'Date' ? t('reportDatasets.base.date') : t('reportDatasets.base.from')}
          disabled={readOnly}
          value={base.inForceFrom ?? ''}
          onChange={(value) => onChange({ ...base, inForceFrom: value === '' ? null : value })}
        />
      )}
      {day === 'Range' && (
        <DateField
          label={t('reportDatasets.base.to')}
          disabled={readOnly}
          value={base.inForceTo ?? ''}
          error={isReversed(base) ? t('reportDatasets.base.reversed') : undefined}
          onChange={(value) => onChange({ ...base, inForceTo: value === '' ? null : value })}
        />
      )}
    </SimpleGrid>
  );
}
