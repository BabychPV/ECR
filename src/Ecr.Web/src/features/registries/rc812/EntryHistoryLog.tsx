import type { JSX } from 'react';
import { Button, Group, Table, Text } from '@mantine/core';
import { useInfiniteQuery } from '@tanstack/react-query';
import { getRegistryEntryHistory, type RegistryEntryHistoryItem } from '@/features/registries/rows/api';
import { t } from '@/shared/i18n';
import { keptRead } from '@/shared/ui/keptRead';
import { Timestamp } from '@/shared/ui/Timestamp';
import { useCellText } from './data';
import { entryHistoryKey, historyChangeLabel, historyValueText } from './entryHistory';
import type { RegistryField } from './rowModel';

/** The log page size. */
export const EntryHistoryPageSize = 50;

export interface EntryHistoryLogProps {
  readonly registryCode: string;
  readonly entryId: number;
  readonly fields: readonly RegistryField[];
}

/**
 * The registry entry change log (RT-15, FEATURE-REGISTRY-TABLES §8.5): who, when and what changed, "was" →
 * "became", newest first, by pages with a cursor.
 *
 * ⚠ `export default` is a `React.lazy()` requirement: the log loads as a separate chunk only when
 * the "History" tab is opened.
 *
 * ⚠ The source is the entry's system versions on the server, so any write path is visible here: form, batch,
 * CSV, sync. Author `null` — a background job without an author.
 */
export default function EntryHistoryLog({ registryCode, entryId, fields }: EntryHistoryLogProps): JSX.Element {
  const cellText = useCellText(fields);
  const history = useInfiniteQuery({
    queryKey: entryHistoryKey(registryCode, entryId),
    queryFn: ({ pageParam }) =>
      getRegistryEntryHistory(registryCode, entryId, { cursor: pageParam, limit: EntryHistoryPageSize }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.nextCursor ?? undefined,
    refetchOnWindowFocus: false,
  });

  const text = (item: RegistryEntryHistoryItem, side: 'old' | 'new'): string =>
    cellText(item.kind === 'value' ? fields.find((field) => field.code === item.field) : undefined, side === 'old' ? item.oldValue : item.newValue, historyValueText(item, side));

  const items = history.data?.pages.flatMap((page) => page.items) ?? [];

  const { lost, notice } = keptRead(history);
  if (lost !== null) return lost;

  if (history.data === undefined) {
    return (
      <Text size="sm" c="dimmed">
        {t('common.loading')}
      </Text>
    );
  }

  if (items.length === 0) {
    return (
      <>
        {notice}
        <Text size="sm" c="dimmed" data-testid="entry-history-empty">
          {t('registries.entryHistory.empty')}
        </Text>
      </>
    );
  }

  return (
    <>
      {notice}
      <Table withTableBorder striped aria-label={t('registries.entryHistory.title')} data-testid="entry-history">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('registries.entryHistory.when')}</Table.Th>
            <Table.Th>{t('registries.entryHistory.author')}</Table.Th>
            <Table.Th>{t('registries.entryHistory.change')}</Table.Th>
            <Table.Th>{t('registries.entryHistory.before')}</Table.Th>
            <Table.Th>{t('registries.entryHistory.after')}</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {items.map((item, index) => (
            // The key is the position: two changes of one field at one moment the server returns as separate rows.
            <Table.Tr key={`${item.at}|${item.kind}|${item.field ?? ''}|${String(index)}`}>
              <Table.Td>
                <Timestamp value={item.at} precise />
              </Table.Td>
              <Table.Td>{item.byDisplayName ?? t('registries.entryHistory.unknownAuthor')}</Table.Td>
              <Table.Td>{historyChangeLabel(item, fields)}</Table.Td>
              <Table.Td>{text(item, 'old')}</Table.Td>
              <Table.Td>{text(item, 'new')}</Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      {history.hasNextPage && (
        <Group justify="center" mt="xs">
          <Button
            variant="default"
            loading={history.isFetchingNextPage}
            onClick={() => void history.fetchNextPage()}
          >
            {t('registries.entryHistory.loadMore')}
          </Button>
        </Group>
      )}
    </>
  );
}
