import { useState, type JSX } from 'react';
import { Alert, Anchor, Button, List, Modal, Stack, Text } from '@mantine/core';
import { Link } from 'react-router-dom';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { periodNameOf } from '@/features/documents/documentPeriod';
import { formatMonthName } from '@/shared/format';
import { t } from '@/shared/i18n';
import { showDone } from '@/shared/ui/notify';
import { problemText } from '@/shared/ui/problemText';
import { useProjectStandIns } from '@/features/standIns/api';
import { isOpen } from '@/features/standIns/model';
import { accessModeBusyItems, useSetDocumentAccessMode, type AccessModeBusyItem, type DocumentAccessMode } from './documentAccessMode';
import { monthQuery } from '@/shared/documentMonth';

/**
 * ✎ P-1129-ACCESS: the project document access mode — state, explanation and switch (an administrator with
 * `Security.ManageRoles` and Manage on the project; for the rest — only the state).
 *
 * ⛔ The client does not decide whether it is allowed: `409 accessModeBusy` is shown as a list of reasons with links to documents the person
 * can see — they are completed or waived, and the switch is pressed again.
 */
export function DocumentAccessModeRow({
  projectId,
  periodKind,
  mode,
  canChange,
}: {
  readonly projectId: number;
  /** `PeriodKind` of the project; without it the periods are named as months. */
  readonly periodKind?: string | undefined;
  readonly mode: DocumentAccessMode;
  readonly canChange: boolean;
}): JSX.Element {
  const [asking, setAsking] = useState(false);
  const change = useSetDocumentAccessMode(projectId);
  const loading = usePendingLoading(change.isPending);
  // Leaving the mode ends the entries of people who work in place of owners: their number is said before it is done.
  const standIns = useProjectStandIns(projectId, asking && mode === 'OwnerScoped');
  const ending = standIns.data?.items.filter(isOpen).length ?? 0;
  const ownerScoped = mode === 'OwnerScoped';
  const next: DocumentAccessMode = ownerScoped ? 'Legacy' : 'OwnerScoped';
  const busy = accessModeBusyItems(change.error);
  const refusal = change.error === null || change.error === undefined ? null : problemText(change.error);

  const close = (): void => {
    setAsking(false);
    change.reset();
  };

  return (
    <div className="ecr-lifecycle-row" data-lifecycle-action="access-mode" data-access-mode={mode}>
      {canChange ? (
        <Button variant="default" onClick={() => setAsking(true)} aria-describedby="lifecycle-access-mode-desc">
          {ownerScoped ? t('projects.accessMode.turnOff') : t('projects.accessMode.turnOn')}
        </Button>
      ) : null}
      <Stack gap="xs" id="lifecycle-access-mode-desc">
        <Text size="sm" fw={500} data-testid="access-mode-current">
          {ownerScoped ? t('projects.accessMode.owner') : t('projects.accessMode.legacy')}
        </Text>
        <Text size="sm">{ownerScoped ? t('projects.accessMode.ownerHint') : t('projects.accessMode.legacyHint')}</Text>
      </Stack>

      <Modal
        opened={asking}
        onClose={close}
        title={ownerScoped ? t('projects.accessMode.turnOffTitle') : t('projects.accessMode.turnOnTitle')}
      >
        <Stack gap="sm">
          <Text size="sm">{ownerScoped ? t('projects.accessMode.turnOffText') : t('projects.accessMode.turnOnText')}</Text>
          {ending > 0 ? (
            <Text size="sm" fw={600} data-testid="access-mode-stand-ins">
              {t('standIn.modeEnds', { n: ending })}
            </Text>
          ) : null}
          {refusal !== null ? (
            <Alert color="statusError" title={refusal.title} data-testid="access-mode-refused">
              <Stack gap="xs">
                {refusal.detail === null ? null : <Text size="sm">{refusal.detail}</Text>}
                {busy !== null && busy.length > 0 ? (
                  <List size="sm" data-testid="access-mode-busy">
                    {busy.map((item, index) => (
                      <List.Item key={`${item.kind}-${String(item.documentId)}-${String(index)}`}>
                        <Anchor component={Link} to={busyHref(item)} size="sm">
                          {item.documentKey}
                        </Anchor>{' '}
                        {busyText(item, periodKind)}
                      </List.Item>
                    ))}
                  </List>
                ) : null}
              </Stack>
            </Alert>
          ) : null}
          <Button
            loading={loading}
            {...(ownerScoped ? { color: 'statusError' } : {})}
            data-autofocus
            onClick={() => {
              if (change.isPending) return;
              change.mutate(next, {
                onSuccess: () => {
                  setAsking(false);
                  showDone(next === 'OwnerScoped' ? t('projects.accessMode.turnedOn') : t('projects.accessMode.turnedOff'));
                },
              });
            }}
          >
            {ownerScoped ? t('projects.accessMode.turnOff') : t('projects.accessMode.turnOn')}
          </Button>
        </Stack>
      </Modal>
    </div>
  );
}

function busyHref(item: AccessModeBusyItem): string {
  const base = `/documents/${String(item.documentId)}`;

  return item.kind === 'SubmittedSheet' ? (item.periodKey === null ? base : `${base}?${monthQuery(item.periodKey)}`) : `${base}?panel=edit-assignments`;
}

/** Key literals, not a template: the catalog guards look for `t('…')` statically. */
function busyText(item: AccessModeBusyItem, kind: string | undefined): string {
  const place = [
    item.sheetCode,
    item.tableCode,
    item.periodKey === null ? null : periodNameOf(item.periodKey, kind),
    item.monthNumber === null ? null : formatMonthName(item.monthNumber),
  ]
    .filter((part): part is string => part !== null && part !== '')
    .join(' · ');
  if (item.kind === 'SubmittedSheet') return t('projects.accessMode.busySubmitted', { place });
  if (item.kind === 'FilledAssignment') return t('projects.accessMode.busyFilled', { place });

  return t('projects.accessMode.busyForeign', { place });
}
