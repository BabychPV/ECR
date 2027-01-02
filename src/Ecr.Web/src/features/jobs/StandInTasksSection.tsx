import { useState, type JSX } from 'react';
import { Anchor, Button, Card, Group, Stack, Text } from '@mantine/core';
import { Link } from 'react-router-dom';
import { useMyStandIns, type StandIn } from '@/features/standIns/api';
import { EndStandInDialog } from '@/features/standIns/EndStandInDialog';
import { documentsText, rightsText, standInDay } from '@/features/standIns/model';
import { t } from '@/shared/i18n';
import { ListPartNote } from '@/shared/ui/ListPartNote';
import { MyTasksSection } from './MyTasksSection';

/** "My tasks": in whose place the reader works now or will. The tasks themselves are in the other sections, as the owner's own would be. */
export function StandInTasksSection({ opened, onNavigate }: { readonly opened: boolean; readonly onNavigate: () => void }): JSX.Element | null {
  const mine = useMyStandIns(opened);
  const [ending, setEnding] = useState<StandIn | null>(null);

  if (mine.error !== null) {
    return (
      <Text size="sm" c="dimmed" mb="md" data-testid="my-tasks-stand-ins-error">
        {t('standIn.tasks.error')}{' '}
        <Anchor component="button" type="button" size="sm" onClick={() => void mine.refetch()}>
          {t('common.retry')}
        </Anchor>
      </Text>
    );
  }

  const entries = mine.data?.byMe ?? [];
  if (entries.length === 0) return null;

  return (
    <MyTasksSection id="my-tasks-stand-ins" title={t('standIn.tasks.title')} count={entries.length}>
      {entries.map((entry) => (
        <Card key={entry.id} withBorder padding="xs" data-stand-in={entry.id}>
          <Stack gap="xs">
            <div>
              <Text size="sm" fw={600}>
                {entry.ownerDisplayName}
              </Text>
              <Text size="xs" c="dimmed">
                {entry.state === 'Planned'
                  ? t('standIn.tasks.planned', { first: standInDay(entry.firstDay), last: standInDay(entry.lastDay) })
                  : t('standIn.tasks.until', { last: standInDay(entry.lastDay) })}
              </Text>
              <Text size="xs" c="dimmed">
                {entry.projectCode} · {documentsText(entry)}
              </Text>
            </div>
            <Text size="sm">{rightsText(entry.mayApprove)}</Text>
            <Group justify="space-between">
              {entry.canEnd ? (
                <Button size="xs" variant="subtle" onClick={() => setEnding(entry)}>
                  {entry.state === 'Planned' ? t('standIn.action.cancel') : t('standIn.action.endNow')}
                </Button>
              ) : null}
              {entry.state === 'OnNow' ? (
                <Anchor component={Link} to={`/documents?projectId=${String(entry.projectId)}`} size="sm" onClick={onNavigate}>
                  {t('standIn.tasks.open')}
                </Anchor>
              ) : null}
            </Group>
          </Stack>
        </Card>
      ))}
      <ListPartNote part={mine.data?.byMePart} />
      {ending === null ? null : <EndStandInDialog entry={ending} onClose={() => setEnding(null)} />}
    </MyTasksSection>
  );
}
