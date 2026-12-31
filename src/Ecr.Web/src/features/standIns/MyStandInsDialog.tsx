import { useState, type JSX } from 'react';
import { Button, Group, Modal, Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ListPartNote } from '@/shared/ui/ListPartNote';
import { useMyStandIns, type MyStandIns, type StandIn } from './api';
import { EndStandInDialog } from './EndStandInDialog';
import { StandInDialog, type StandInFor } from './StandInDialog';
import { StandInTable } from './StandInTable';
import { isOpen } from './model';

type Step = { readonly kind: 'list' } | { readonly kind: 'set' } | { readonly kind: 'change' | 'end'; readonly entry: StandIn };

export function ownChoices(mine: MyStandIns, userId: number): StandInFor[] {
  return mine.projects.map((p) => ({ ...p, ownerUserId: userId, ownerName: null, canAllowApproval: true }));
}

/** The owner's own page of people who work in their place: who does now, who did, and setting the next one. */
export function MyStandInsDialog({ userId, onClose }: { readonly userId: number; readonly onClose: () => void }): JSX.Element {
  const mine = useMyStandIns();
  const [step, setStep] = useState<Step>({ kind: 'list' });
  const back = (): void => setStep({ kind: 'list' });

  if (mine.data !== undefined && (step.kind === 'set' || step.kind === 'change')) {
    return (
      <StandInDialog
        choices={ownChoices(mine.data, userId)}
        entries={mine.data.forMe}
        entry={step.kind === 'change' ? step.entry : null}
        onClose={back}
      />
    );
  }

  if (step.kind === 'end') return <EndStandInDialog entry={step.entry} onClose={back} />;

  const nobody = mine.data?.forMe.some(isOpen) !== true;

  return (
    <Modal opened onClose={onClose} title={t('projects.tab.standIns')} size="min(72rem, 95vw)">
      <AsyncBoundary isPending={mine.isPending} error={mine.error} data={mine.data} skeleton="table" onRetry={() => void mine.refetch()}>
        {(data) => (
          <Stack gap="sm" data-testid="my-stand-ins">
            {nobody ? <Text fw={600}>{t('standIn.nobody')}</Text> : null}
            <Text size="sm">{t('standIn.intro')}</Text>
            {data.forMe.length === 0 ? null : (
              <StandInTable
                entries={data.forMe}
                by="project"
                onChange={(entry) => setStep({ kind: 'change', entry })}
                onEnd={(entry) => setStep({ kind: 'end', entry })}
              />
            )}
            <ListPartNote part={data.part} />
            <Group justify="flex-end" gap="sm">
              <Button variant="default" onClick={onClose}>
                {t('common.close')}
              </Button>
              {data.projects.length === 0 ? null : (
                <Button onClick={() => setStep({ kind: 'set' })} data-autofocus data-testid="my-stand-ins-set">
                  {t('standIn.action.set')}
                </Button>
              )}
            </Group>
          </Stack>
        )}
      </AsyncBoundary>
    </Modal>
  );
}
