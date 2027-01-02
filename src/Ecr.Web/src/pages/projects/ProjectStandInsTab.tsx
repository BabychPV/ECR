import { useState, type JSX } from 'react';
import { Button, Group, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { projectsQuery } from '@/features/projects/allProjects';
import { useProjectStandIns, type StandIn } from '@/features/standIns/api';
import { EndStandInDialog } from '@/features/standIns/EndStandInDialog';
import { StandInDialog } from '@/features/standIns/StandInDialog';
import { StandInTable } from '@/features/standIns/StandInTable';
import { t } from '@/shared/i18n';
import { useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ListPartNote } from '@/shared/ui/ListPartNote';

type Asked = { readonly kind: 'set' } | { readonly kind: 'change' | 'end'; readonly entry: StandIn };

/** Who works in place of whom in one project, for a person who manages it. */
export function ProjectStandInsTab({ projectId }: { readonly projectId: number }): JSX.Element {
  const session = useSession();
  const projects = useQuery({ ...projectsQuery });
  const projectCode = projects.data?.items.find((item) => item.id === projectId)?.code ?? '';
  const query = useProjectStandIns(projectId);
  const [asked, setAsked] = useState<Asked | null>(null);
  const close = (): void => setAsked(null);

  return (
    <AsyncBoundary isPending={query.isPending} error={query.error} data={query.data} skeleton="table" onRetry={() => void query.refetch()}>
      {(page) => (
        <Stack gap="md" data-testid="project-stand-ins">
          <Group justify="space-between" align="flex-start">
            <Text size="sm" c="dimmed" maw={640}>
              {t('standIn.projectIntro')}
            </Text>
            {page.canSet && page.owners.length > 0 ? (
              <Button onClick={() => setAsked({ kind: 'set' })} data-testid="project-stand-ins-set">
                {t('standIn.action.set')}
              </Button>
            ) : null}
          </Group>
          {page.items.length === 0 ? (
            <Text size="sm">{t('standIn.projectEmpty')}</Text>
          ) : (
            <StandInTable
              entries={page.items}
              by="owner"
              onChange={(entry) => setAsked({ kind: 'change', entry })}
              onEnd={(entry) => setAsked({ kind: 'end', entry })}
            />
          )}
          <ListPartNote part={page.part} />
          {asked?.kind === 'set' || asked?.kind === 'change' ? (
            <StandInDialog
              choices={page.owners.map((o) => ({
                projectId,
                projectCode,
                ownerUserId: o.userId,
                ownerName: o.userId === session.data?.userId && page.owners.length === 1 ? null : o.displayName,
                today: page.today,
                documentCount: o.documentCount,
                canAllowApproval: o.canAllowApproval,
              }))}
              entries={page.items}
              entry={asked.kind === 'change' ? asked.entry : null}
              ownerGetsLetter={page.ownerGetsLetter}
              onClose={close}
            />
          ) : null}
          {asked?.kind === 'end' ? <EndStandInDialog entry={asked.entry} onClose={close} /> : null}
        </Stack>
      )}
    </AsyncBoundary>
  );
}
