import { useState, type JSX } from 'react';
import { Stack } from '@mantine/core';
import { t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import { useMyStandIns, type StandIn } from './api';
import { EndStandInDialog } from './EndStandInDialog';
import { documentsText, standInDay } from './model';
import { ownChoices } from './MyStandInsDialog';
import { StandInDialog } from './StandInDialog';

/** Over the list of documents, for the owner: who works in their place today, with the two things to do about it. */
export function OwnerStandInBanner({ userId, projectId }: { readonly userId: number; readonly projectId: number | null }): JSX.Element | null {
  const mine = useMyStandIns();
  const [asked, setAsked] = useState<{ readonly kind: 'change' | 'end'; readonly entry: StandIn } | null>(null);
  if (mine.data === undefined) return null;

  const now = mine.data.forMe.filter((entry) => entry.state === 'OnNow' && (projectId === null || entry.projectId === projectId));
  const close = (): void => setAsked(null);

  return (
    <>
      {now.length === 0 ? null : (
        <Stack gap="xs" mb="sm">
          {now.map((entry) => (
            <Banner
              key={entry.id}
              testId="owner-stand-in-banner"
              text={t('standIn.ownerBanner', {
                name: entry.standInDisplayName,
                last: standInDay(entry.lastDay),
                project: entry.projectCode,
                documents: documentsText(entry),
              })}
              actions={[
                ...(entry.canChange ? [{ label: t('standIn.action.changeDates'), onClick: () => setAsked({ kind: 'change', entry }) }] : []),
                ...(entry.canEnd ? [{ label: t('standIn.action.endNow'), onClick: () => setAsked({ kind: 'end', entry }) }] : []),
              ]}
            />
          ))}
        </Stack>
      )}
      {asked?.kind === 'change' ? (
        <StandInDialog choices={ownChoices(mine.data, userId)} entries={mine.data.forMe} entry={asked.entry} onClose={close} />
      ) : null}
      {asked?.kind === 'end' ? <EndStandInDialog entry={asked.entry} onClose={close} /> : null}
    </>
  );
}
