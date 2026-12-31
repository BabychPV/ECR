import type { JSX } from 'react';
import { Badge, Button, Group, Table, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { StandIn } from './api';
import { documentsText, standInDay, stateText } from './model';

/** Entries as a table: for one owner (with the project), or for a project (with the owner). */
export function StandInTable({
  entries,
  by,
  onChange,
  onEnd,
}: {
  readonly entries: readonly StandIn[];
  readonly by: 'project' | 'owner';
  readonly onChange: (entry: StandIn) => void;
  readonly onEnd: (entry: StandIn) => void;
}): JSX.Element {
  return (
    <Table.ScrollContainer minWidth={640}>
      <Table data-testid="stand-in-table">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{by === 'owner' ? t('standIn.column.owner') : t('standIn.column.project')}</Table.Th>
            <Table.Th>{t('standIn.column.standIn')}</Table.Th>
            <Table.Th>{t('standIn.column.documents')}</Table.Th>
            <Table.Th>{t('standIn.column.mayApprove')}</Table.Th>
            <Table.Th>{t('standIn.column.firstDay')}</Table.Th>
            <Table.Th>{t('standIn.column.lastDay')}</Table.Th>
            <Table.Th>{t('standIn.column.setBy')}</Table.Th>
            <Table.Th>{t('standIn.column.state')}</Table.Th>
            <Table.Th>{t('standIn.column.actions')}</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {entries.map((entry) => (
            <Table.Tr key={entry.id} data-stand-in={entry.id} data-state={entry.state}>
              <Table.Td>{by === 'owner' ? entry.ownerDisplayName : entry.projectCode}</Table.Td>
              <Table.Td>
                {entry.standInDisplayName}
                {entry.standInIsActive ? null : (
                  <Text size="xs" c="statusWarning">
                    {t('standIn.accountOff')}
                  </Text>
                )}
              </Table.Td>
              <Table.Td title={entry.documents.map((d) => d.businessKey).join(', ')}>{documentsText(entry)}</Table.Td>
              <Table.Td>{entry.mayApprove ? t('grid.boolYes') : t('grid.boolNo')}</Table.Td>
              <Table.Td style={{ whiteSpace: 'nowrap' }}>{standInDay(entry.firstDay)}</Table.Td>
              <Table.Td style={{ whiteSpace: 'nowrap' }}>{standInDay(entry.lastDay)}</Table.Td>
              <Table.Td>{entry.createdByDisplayName ?? '—'}</Table.Td>
              <Table.Td>
                <Badge variant="light" miw="max-content" color={entry.state === 'OnNow' ? 'statusSuccess' : entry.state === 'Planned' ? 'brand' : 'gray'}>
                  {stateText(entry)}
                </Badge>
              </Table.Td>
              <Table.Td>
                <Group gap="xs" wrap="nowrap">
                  {entry.canChange ? (
                    <Button size="xs" variant="subtle" onClick={() => onChange(entry)} aria-label={t('standIn.action.changeOf', { name: entry.standInDisplayName })}>
                      {t('standIn.action.change')}
                    </Button>
                  ) : null}
                  {entry.canEnd ? (
                    <Button
                      size="xs"
                      variant="subtle"
                      color="statusError"
                      onClick={() => onEnd(entry)}
                      aria-label={t('standIn.action.endOf', { name: entry.standInDisplayName })}
                    >
                      {entry.state === 'Planned' ? t('standIn.action.cancel') : t('standIn.action.endNow')}
                    </Button>
                  ) : null}
                </Group>
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Table.ScrollContainer>
  );
}
