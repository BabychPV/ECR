import { useEffect, type JSX } from 'react';
import { Alert, Autocomplete, Button, Group, Skeleton, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { AvailableResultDto, ColumnShownResultDto, TableResultsDto } from '@/api/types';
import { formatMonthName, formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { unitNames } from '@/features/units/unitChoice';
import type { ColumnDraft } from './column';
import { useUnitOptions } from './useUnitOptions';

const same = (a: string, b: string | null): boolean => b !== null && a.toUpperCase() === b.toUpperCase();

/**
 * Which result of a methodology a month column shows (fx-column-shows-result). An empty field works as before: the code of the column
 * decides, and the placeholder says what it gives. A name no methodology has yet can be typed; then the form says that the column stays
 * empty until such a methodology is published.
 *
 * ⚠ Only for tables with months in columns: elsewhere the server has no link between a month and a result, so there is no field.
 */
export function ColumnResultField({
  templateVersionId,
  tableId,
  draft,
  disabled,
  onChange,
}: {
  readonly templateVersionId: number;
  readonly tableId: number;
  readonly draft: ColumnDraft;
  readonly disabled: boolean;
  readonly onChange: (next: ColumnDraft) => void;
}): JSX.Element | null {
  const { units } = useUnitOptions(true);
  const results = useQuery({
    queryKey: queryKeys.templates.tableResults(templateVersionId, tableId),
    queryFn: () =>
      apiFetch<TableResultsDto>(`/api/v1/template-versions/${String(templateVersionId)}/tables/${String(tableId)}/results`),
    staleTime: 0,
    gcTime: 0,
  });

  const shown = results.data?.columns?.find((column) => column.columnCode === draft.code);
  const chosen = shown?.isChosen === true ? shown.result : null;

  // The stored choice belongs to a month: another month moves it along, no month takes it away.
  const moved = chosen !== null && draft.result === null && shown?.monthNumber !== draft.monthNumber;
  useEffect(() => {
    if (moved) onChange({ ...draft, result: { name: draft.monthNumber === null ? '' : chosen, wholeGroup: false } });
  }, [moved, chosen, draft, onChange]);

  if (results.error !== null) return <ErrorAlert error={results.error} onRetry={() => void results.refetch()} />;
  if (results.isPending) return <Skeleton height={60} radius="sm" data-column-result="pending" />;
  if (results.data.canChoose !== true) return null;

  if (draft.monthNumber === null) {
    return <Autocomplete label={t('columns.result')} placeholder={t('columns.result.monthFirst')} disabled value="" data={[]} />;
  }

  const name = (draft.result?.name ?? chosen ?? '').trim();
  const byCode = shown?.isChosen === false ? shown.result : null;
  const set = (next: string, wholeGroup: boolean): void => onChange({ ...draft, result: { name: next, wholeGroup } });
  const wholeGroup = draft.result?.wholeGroup ?? false;
  const { available, columns } = results.data;
  // The server names the unit of a result by its code; a code that is in no catalogue stays as it is.
  const unitName = (code: string): string => {
    const unit = units.data?.find((known) => known.code === code);
    return unit === undefined ? code : unitNames(units.data ?? [])(unit);
  };

  return (
    <Stack gap="xs" data-column-result="">
      <Autocomplete
        label={t('columns.result')}
        description={t('columns.result.hint')}
        placeholder={byCode === null ? t('columns.result.notChosen') : t('columns.result.byCode', { result: byCode })}
        disabled={disabled}
        maxLength={64}
        data={[...new Set(available.map((item) => item.result))]}
        renderOption={({ option }) => <Option name={option.value} available={available} unitName={unitName} />}
        value={draft.result?.name ?? chosen ?? ''}
        onChange={(value) => set(value, wholeGroup)}
      />
      <State name={name} byCode={byCode} draft={draft} available={available} columns={columns} />
      {name !== '' && !disabled && (
        <WholeGroup column={shown} month={draft.monthNumber} columns={columns} pressed={wholeGroup} onPress={() => set(name, !wholeGroup)} />
      )}
    </Stack>
  );
}

function Option({
  name,
  available,
  unitName,
}: {
  readonly name: string;
  readonly available: readonly AvailableResultDto[];
  readonly unitName: (code: string) => string;
}): JSX.Element {
  const own = available.filter((item) => item.result === name);
  return (
    <Group gap="xs">
      <Text size="sm">{`${name}, ${unitName(own[0]?.unitCode ?? '')}`}</Text>
      <Text size="xs" c="dimmed">
        {own.map((item) => localized(item.methodologyNameL10n)).join(', ')}
      </Text>
    </Group>
  );
}

/** What will happen with the column: connected, empty and why. */
function State({
  name,
  byCode,
  draft,
  available,
  columns,
}: {
  readonly name: string;
  readonly byCode: string | null;
  readonly draft: ColumnDraft;
  readonly available: readonly AvailableResultDto[];
  readonly columns: readonly ColumnShownResultDto[];
}): JSX.Element {
  const taken =
    name === ''
      ? undefined
      : columns.find((column) => column.columnCode !== draft.code && column.monthNumber === draft.monthNumber && same(name, column.result));
  if (taken !== undefined) {
    return (
      <Alert color="statusWarning" data-result-state="taken">
        {t('columns.result.taken', {
          month: formatMonthName(taken.monthNumber),
          result: name,
          column: localized(taken.columnNameL10n),
        })}
      </Alert>
    );
  }

  const result = name === '' ? (byCode ?? '') : name;
  if (result === '') {
    return (
      <Alert color="statusWarning" data-result-state="none">
        {t('columns.result.none')}
      </Alert>
    );
  }

  const fits = available.filter((item) => same(result, item.result));
  const methodologies = fits.map((item) => localized(item.methodologyNameL10n)).join(', ');
  switch (fits.length) {
    case 0:
      return (
        <Alert color="statusWarning" data-result-state="unknown">
          {t('columns.result.unknown', { result })}
        </Alert>
      );
    case 1:
      return (
        <Alert color="brand" data-result-state="connects">
          {t('columns.result.connects', { methodology: methodologies })}
        </Alert>
      );
    default:
      return (
        <Alert color="statusWarning" data-result-state="several">
          {t('columns.result.several', { result, methodologies })}
        </Alert>
      );
  }
}

/** One press for the other months of the header group; not offered when the group has one month twice (a group of a month, not of a result). */
function WholeGroup({
  column,
  month,
  columns,
  pressed,
  onPress,
}: {
  readonly column: ColumnShownResultDto | undefined;
  readonly month: number;
  readonly columns: readonly ColumnShownResultDto[];
  readonly pressed: boolean;
  readonly onPress: () => void;
}): JSX.Element | null {
  if (column === undefined || column.headerGroupId === null) return null;
  const others = columns.filter((item) => item.headerGroupId === column.headerGroupId && item.columnCode !== column.columnCode);
  if (others.length === 0 || new Set([month, ...others.map((item) => item.monthNumber)]).size !== others.length + 1) return null;

  return (
    <Alert color="brand" data-result-group={others.length}>
      <Text size="sm" mb="xs">
        {t('columns.result.group', {
          group: localized(column.headerGroupNameL10n),
          count: formatNumber(others.length),
          months: others.map((item) => formatMonthName(item.monthNumber)).join(', '),
        })}
      </Text>
      <Group gap="sm">
        {pressed && (
          <Text size="sm" role="status">
            <span aria-hidden="true">✓ </span>
            {t('columns.result.groupChosen')}
          </Text>
        )}
        {/* One button in both states: the focus of the keyboard stays on it. */}
        <Button size="xs" variant="default" onClick={onPress}>
          {pressed ? t('templates.undo') : t('columns.result.groupSet')}
        </Button>
      </Group>
    </Alert>
  );
}
