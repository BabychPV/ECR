import { useEffect, useRef, type JSX } from 'react';
import { Alert, Button, Progress, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { returnRuns, type UnarchiveReturnView } from './unarchiveApi';

/**
 * H14: the return of a project from the archive that runs as a job. The state comes from the server, so it is here after a reload of the page and for
 * everybody who manages the project. A return that failed or was stopped has changed nothing: the panel says so, why, and what to do next.
 */
export function ArchiveReturn({
  current,
  stopping,
  onStop,
  onEnded,
}: {
  /** The running return, or the last one that did not open the project; `null` - neither. */
  readonly current: UnarchiveReturnView | null;
  /** This page has asked to stop it, and it has not ended yet. */
  readonly stopping: boolean;
  /** The person wants to stop it: the page asks first what he means. */
  readonly onStop: () => void;
  /** The return this page has seen running is over; `opened` - without a failure or a stop. */
  readonly onEnded: (opened: boolean) => void;
}): JSX.Element | null {
  const runs = returnRuns(current);
  const ran = useRef(false);

  useEffect(() => {
    if (ran.current && !runs) onEnded(current === null);
    ran.current = runs;
    // Only the end of the return counts, not every step of its progress.
  }, [runs]);

  if (current === null) return null;

  if (!runs) {
    return (
      <Alert color="statusError" variant="light" mb="sm" data-unarchive-return={current.state}>
        {current.state === 'Failed'
          ? t('projects.unarchiveReturn.failed', { error: current.error ?? '—' })
          : t('projects.unarchiveReturn.stopped')}
      </Alert>
    );
  }

  return (
    <Alert color="statusInfo" variant="light" mb="sm" title={t('projects.unarchiveReturn.running')} tabIndex={-1} data-unarchive-return={current.state}>
      <Progress color="var(--ecr-accent)" value={current.percent} mb="xs" aria-label={t('projects.unarchiveReturn.running')} />
      {current.message != null && <Text size="sm">{current.message}</Text>}
      <Text size="sm" c="dimmed">
        {t('projects.unarchiveReturn.runningHint')}
      </Text>
      {current.mayStop === true && (
        <Button size="xs" mt="xs" variant="outline" color="statusError" disabled={stopping} onClick={onStop} data-unarchive-stop="">
          {t(stopping ? 'projects.unarchiveReturn.stopping' : 'projects.unarchiveReturn.stop')}
        </Button>
      )}
    </Alert>
  );
}
