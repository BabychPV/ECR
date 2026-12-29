import { Suspense, useState, type JSX } from 'react';
import { Button, Group, Stack, Table, Tabs, Text } from '@mantine/core';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import type { RegistryDefDto } from '@/api/types';
import { getRegistryRows, type RegistryRow } from '@/features/registries/rows/api';
import { RegistryEntryEditor, ValidityEditor } from '@/features/registries/RegistryEntryEditor';
import { formatDateOnly } from '@/shared/format';
import { localized } from '@/shared/i18n/localized';
import { lazyPart } from '@/shared/ui/lazyPart';
import { t } from '@/shared/i18n';
import { DetailDrawer } from '@/shared/ui/DetailDrawer';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { KeyValue } from '@/shared/ui/KeyValue';
import { rowsKey, useCellText } from './data';
import { entryPanelId } from './entryPanel';
import type { RegistryField } from './rowModel';

const DateInput = lazyPart(async () => ({ default: (await import('@/shared/dates/DateInputWithStyles')).DateInput }));

/** The entry change log (RT-15) — a separate chunk, only when the "History" tab is opened. */
const EntryHistoryLog = lazyPart(() => import('./EntryHistoryLog'));

// ✎ D-132: `entryPanelId` is in `./entryPanel`: the data page reads `?panel=` without this module (the drawer is lazy).
export { entryPanelId };

/**
 * The end of the chosen day in local time as a UTC moment — `asOfUtc` for "values as of".
 *
 * ⚠ The end of the day, not midnight: "as of 27 September" reads as "what they were on that day",
 * i.e. with all edits made on the 27th.
 */
export function endOfLocalDayUtc(day: Date): string {
  return new Date(day.getFullYear(), day.getMonth(), day.getDate(), 23, 59, 59, 999).toISOString();
}

export interface EntryDrawerProps {
  readonly registry: RegistryDefDto;
  readonly row: RegistryRow;
  readonly fields: readonly RegistryField[];
  readonly asOf: string | null;
  readonly readOnly: boolean;
}

/**
 * The entry drawer (§8.5): details, change log and values "as of" a system time moment.
 *
 * The "History" tab is the change log (who, when, what, "was" → "became"; `GET …/entries/{id}/history`,
 * RT-15), and below it — the entry values as of the chosen day (`GET …/rows?asOfUtc=`) next to
 * the current ones.
 */
export function EntryDrawer({ registry, row, fields, asOf, readOnly }: EntryDrawerProps): JSX.Element {
  const queryClient = useQueryClient();
  const cellText = useCellText(fields);
  const shown = (of: RegistryRow, field: RegistryField): string => {
    const value = of.values[field.code];
    return cellText(field, value?.value ?? null, value?.display ?? value?.value ?? '');
  };
  // D-212: a non-temporal registry has no calendar validity — no date fields and no "Validity" action.
  const temporal = registry.isTemporal || asOf !== null;
  const [day, setDay] = useState<Date | null>(null);
  const [editing, setEditing] = useState<'name' | 'validity' | null>(null);
  const [tab, setTab] = useState<string | null>('details');
  const asOfUtc = day === null ? null : endOfLocalDayUtc(day);

  // ⛔ An exact `id` filter, not `q: row.code`: `q` is a substring of the code, name and text fields with
  // a limit, and a short code (`N2`, `C1`) got lost behind 50 foreign rows with a smaller Id — the drawer
  // said "the entry did not exist yet", which is untrue (L9-08).
  const past = useQuery({
    queryKey: rowsKey(registry.code, asOf, `#${String(row.id)}`, asOfUtc),
    queryFn: () =>
      getRegistryRows(registry.code, { ...(asOf ? { asOf } : {}), ids: [row.id], ...(asOfUtc ? { asOfUtc } : {}), limit: 1 }),
    enabled: asOfUtc !== null,
  });
  const then = past.data?.items.find((item) => item.id === row.id);

  const refresh = (): void => {
    setEditing(null);
    void queryClient.invalidateQueries({ queryKey: ['registries'] });
  };

  return (
    <DetailDrawer
      panelId={entryPanelId(row.id)}
      title={row.display}
      subtitle={row.code}
      closeLabel={t('common.close')}
      size="lg"
    >
      <Tabs value={tab} onChange={setTab}>
        <Tabs.List>
          <Tabs.Tab value="details">{t('registries.data.details')}</Tabs.Tab>
          <Tabs.Tab value="history">{t('registries.tabHistory')}</Tabs.Tab>
        </Tabs.List>

        <Tabs.Panel value="details" pt="md">
          <Stack gap="md">
            <KeyValue
              items={[
                { label: t('registries.code'), value: row.code, mono: true },
                { label: t('registries.name'), value: row.display },
                ...(temporal
                  ? [
                      { label: t('registries.validFrom'), value: row.validFrom ?? '' },
                      { label: t('registries.validTo'), value: row.validTo ?? '' },
                    ]
                  : []),
                ...fields
                  .filter((field) => field.isRetired !== true || (row.values[field.code]?.value ?? '') !== '')
                  .map((field) => ({
                    label: `${localized(field.nameL10n) || field.code}${field.isRetired === true ? ` (${t('registries.field.retired')})` : ''}`,
                    value: shown(row, field),
                  })),
              ]}
            />
            {!readOnly && (
              <Group gap="xs">
                <Button variant="default" onClick={() => setEditing('name')}>
                  {t('registries.editEntry')}
                </Button>
                {temporal && (
                  <Button variant="default" onClick={() => setEditing('validity')}>
                    {t('registries.validity')}
                  </Button>
                )}
              </Group>
            )}
          </Stack>
        </Tabs.Panel>

        <Tabs.Panel value="history" pt="md">
          <Stack gap="sm">
            <Text size="sm" fw={600}>{t('registries.entryHistory.title')}</Text>
            {/* ⚠ Only on the open tab: `Tabs` keeps panels mounted, and without the condition the chunk and the log request
                would go on every drawer opening. */}
            {tab === 'history' && (
              <Suspense fallback={<Text size="sm" c="dimmed">{t('common.loading')}</Text>}>
                <EntryHistoryLog registryCode={registry.code} entryId={row.id} fields={fields} />
              </Suspense>
            )}

            <Suspense fallback={null}>
              <DateInput
                size="xs"
                label={t('registries.data.valuesAsOf')}
                description={t('registries.data.valuesAsOfHint')}
                clearable
                value={day}
                onChange={setDay}
                maxDate={new Date()}
              />
            </Suspense>

            {past.error !== null && <ErrorAlert error={past.error} />}
            {asOfUtc !== null && past.isSuccess && then === undefined && (
              <Text size="sm" c="dimmed">
                {t('registries.data.notYetThen', { date: formatDateOnly(day) ?? '' })}
              </Text>
            )}
            {then !== undefined && (
              <Table withTableBorder aria-label={t('registries.data.valuesAsOf')}>
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>{t('registries.field')}</Table.Th>
                    <Table.Th>{formatDateOnly(day)}</Table.Th>
                    <Table.Th>{t('registries.data.now')}</Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {fields.map((field) => {
                    const before = shown(then, field);
                    const now = shown(row, field);
                    const changed = before !== now;
                    return (
                      <Table.Tr key={field.code} data-changed={changed ? 'true' : undefined}>
                        <Table.Td>{localized(field.nameL10n) || field.code}</Table.Td>
                        <Table.Td>{before}</Table.Td>
                        <Table.Td fw={changed ? 600 : undefined}>
                          {now}
                          {changed && <Text span size="xs" c="dimmed">{` · ${t('registries.data.changedSince')}`}</Text>}
                        </Table.Td>
                      </Table.Tr>
                    );
                  })}
                </Table.Tbody>
              </Table>
            )}
          </Stack>
        </Tabs.Panel>
      </Tabs>

      <RegistryEntryEditor registry={registry} entry={row} opened={editing === 'name'} onClose={refresh} />
      <ValidityEditor registryCode={registry.code} entry={editing === 'validity' ? row : null} onClose={refresh} />
    </DetailDrawer>
  );
}

