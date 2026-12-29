import { Suspense, useState, type JSX, type RefObject } from 'react';
import { isActiveJob } from '@/features/jobs/myTasks';
import { useMigrationJobCompletion } from './useMigrationJobCompletion';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/**
 * ✎ b18 D-132: the template version migration task, its completion and the dialog (D-2) — a separate chunk on first open
 * (`VersionMigrationAction` leaves the menu item in the route). The host stays mounted, so the task completion survives
 * closing the dialog.
 */
const loadVersionMigrationDialog = () => import('./VersionMigrationDialog');
const VersionMigrationDialog = lazyPart(async () => ({
  default: (await loadVersionMigrationDialog()).VersionMigrationDialog,
}), DialogNotLoaded);

export interface VersionMigrationHostProps {
  readonly documentId: number;
  readonly opened: boolean;
  readonly allowed: boolean;
  /** The menu button the dialog was opened from: focus returns to it on close. */
  readonly trigger: RefObject<HTMLElement | null>;
  readonly onOpenedChange: (opened: boolean) => void;
}

export default function VersionMigrationHost({
  documentId,
  opened,
  allowed,
  trigger,
  onOpenedChange,
}: VersionMigrationHostProps): JSX.Element | null {
  // D-2: the migration task and its completion live here and survive closing the dialog.
  const [jobId, setJobId] = useState<string | null>(null);
  const [typedAtRisk, setTypedAtRisk] = useState(false);
  const job = useMigrationJobCompletion(
    jobId,
    opened,
    () => {
      setJobId(null);
      onOpenedChange(false);
    },
    typedAtRisk,
  );
  const jobActive = jobId !== null && (job.data === undefined ? job.error === null : isActiveJob(job.data.state));

  const close = () => {
    onOpenedChange(false);
    window.setTimeout(() => trigger.current?.focus(), 0);
    // A finished (refused) task is not carried into the next opening; one that is running - stays.
    if (!jobActive) setJobId(null);
  };

  if (!allowed || !opened) return null;

  return (
    <Suspense fallback={null}>
      <VersionMigrationDialog
        documentId={documentId}
        onClose={close}
        jobId={jobId}
        onJobChange={(id, typed = false) => {
          setJobId(id);
          setTypedAtRisk(typed);
        }}
      />
    </Suspense>
  );
}
