import { useMemo, type JSX } from 'react';
import { Anchor, Group, Select, Text, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { Link, useSearchParams } from 'react-router-dom';
import { useProjectPeriodName, type ProjectPeriodName } from '@/features/projects/projectPeriodName';
import { formatNumber } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { TwoLine } from '@/shared/ui/TwoLine';
import { getPermitUsages, type PermitUsageItem } from '../api/usagesApi';
import {
  fieldLabel,
  parsePeriodParam,
  periodOptions,
  placeCount,
  summaryText,
  usageHref,
  usageKey,
  UsagePeriodParam,
  wherePrimary,
  whereSecondary,
} from './usageModel';

/** Cache key under `['permits', …]`: actions on a permit reset the whole subdomain (`permitKeys.scope`). */
export function permitUsagesKey(permitId: number, periodKey: number | null) {
  return ['permits', 'usages', permitId, periodKey ?? 'all'] as const;
}

function columns(filterPeriod: number | null, periodName: ProjectPeriodName): readonly DataTableColumn<PermitUsageItem>[] {
  return [
    {
      key: 'document',
      label: t('permits.usage.col.document'),
      minWidth: 180,
      sortValue: (item) => item.documentKey.toLocaleLowerCase(),
      render: (item) => (
        <TwoLine
          primary={
            <Anchor component={Link} to={usageHref(item, filterPeriod)} size="sm" data-usage-open={item.documentId}>
              {item.documentKey}
            </Anchor>
          }
          secondary={item.projectCode}
          mono
        />
      ),
    },
    {
      key: 'period',
      label: t('permits.usage.col.period'),
      sortValue: (item) => item.periodKey,
      render: (item) => (item.periodKey === null ? null : periodName(item.periodKey, item)),
    },
    {
      key: 'where',
      label: t('permits.usage.col.where'),
      minWidth: 200,
      sortValue: (item) => [wherePrimary(item).toLocaleLowerCase(), item.rowOrdinal],
      render: (item) => <TwoLine primary={wherePrimary(item)} secondary={whereSecondary(item)} />,
    },
    {
      key: 'field',
      label: t('permits.usage.col.field'),
      minWidth: 160,
      sortValue: (item) => fieldLabel(item).toLocaleLowerCase(),
      render: (item) => <TwoLine primary={fieldLabel(item)} secondary={item.fieldCode} mono />,
    },
  ];
}

export interface PermitUsageTabProps {
  readonly permitId: number;
}

/**
 * Tab "Used in" of the permit card (PERMIT-USAGE, item 3 of the plan; mockup `screens-data.js` — tab "Where used" of a registry
 * entry with a counter and a list of places): documents, period, sheet · table · row or header where the permit is chosen
 * as a value. Data — `GET /permits/{id}/usages`; the period filter — `?period=` in the address (the server filters itself, the counters
 * count everything under the filter).
 *
 * ⚠ Filter options are periods from the list WITHOUT the filter (a separate query, the same cache as the initial display): after
 * choosing a period the list contains only it, and the other options would otherwise vanish. If the list is truncated (`truncated`),
 * the options may be incomplete — the strip above the table says so.
 */
export function PermitUsageTab({ permitId }: PermitUsageTabProps): JSX.Element {
  const [params, setParams] = useSearchParams();
  const periodKey = parsePeriodParam(params.get(UsagePeriodParam));

  const all = useQuery({
    queryKey: permitUsagesKey(permitId, null),
    queryFn: () => getPermitUsages(permitId),
  });
  const filteredQuery = useQuery({
    queryKey: permitUsagesKey(permitId, periodKey),
    queryFn: () => getPermitUsages(permitId, periodKey === null ? {} : { periodKey }),
    enabled: periodKey !== null,
  });
  const current = periodKey === null ? all : filteredQuery;
  const periodName = useProjectPeriodName();

  const options = useMemo(() => {
    const known = periodOptions(all.data?.items ?? [], periodName);
    if (periodKey !== null && !known.some((option) => option.value === String(periodKey))) {
      known.unshift({ value: String(periodKey), label: periodName(periodKey, null) });
    }

    return [{ value: '', label: t('permits.usage.allPeriods') }, ...known];
  }, [all.data, periodKey, periodName]);

  const setPeriod = (value: string | null): void => {
    const next = new URLSearchParams(params);
    if (value === null || value === '') next.delete(UsagePeriodParam);
    else next.set(UsagePeriodParam, value);
    setParams(next, { replace: true });
  };

  const data = current.data;

  return (
    <section aria-labelledby="pp-usage-title" className="pp-section" data-permit-usage={data === undefined ? 'loading' : 'ready'}>
      <Group justify="space-between" align="flex-end" wrap="wrap" gap="sm">
        <div>
          <Title order={2} size="h4" id="pp-usage-title">
            {t('permits.usage.title')}
          </Title>
          <Text size="sm" c="dimmed">
            {t('permits.usage.note')}
          </Text>
          {/* Always and to everybody: shown only when something was left out, it would tell the reader that there is something. */}
          <Text size="sm" data-usage-closed="">
            {t('usage.closedNotCounted')}
          </Text>
        </div>
        <Select
          id="pp-usage-period"
          label={t('permits.usage.period')}
          data={options}
          value={periodKey === null ? '' : String(periodKey)}
          onChange={setPeriod}
          allowDeselect={false}
          miw={220}
          comboboxProps={{ withinPortal: true }}
        />
      </Group>

      {data !== undefined && (
        <Text size="sm" data-usage-summary="">
          {summaryText(data)}
        </Text>
      )}

      {data?.truncated === true && (
        <Banner
          tone="info"
          title={t('permits.usage.truncatedTitle')}
          text={t('permits.usage.truncatedText', {
            shown: formatNumber(data.items.length),
            links: formatNumber(placeCount(data)),
          })}
        />
      )}

      <DataTable<PermitUsageItem>
        columns={columns(periodKey, periodName)}
        rows={data?.items}
        rowKey={usageKey}
        isPending={current.isPending}
        error={current.error}
        onRetry={() => void current.refetch()}
        caption={t('permits.usage.caption')}
        emptyTitle={t('permits.usage.emptyTitle')}
        emptyHint={t('permits.usage.emptyHint')}
        emptyHeadingOrder={3}
        filtered={periodKey !== null}
        noMatchTitle={t('permits.usage.noMatchTitle')}
        noMatchHint={t('permits.usage.noMatchHint')}
        onClearFilters={() => setPeriod(null)}
        clearFiltersLabel={t('permits.usage.showAll')}
      />
    </section>
  );
}
