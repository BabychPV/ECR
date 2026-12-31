import { Anchor, Stack, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation } from '@tanstack/react-query';
import { useNavigate } from 'react-router-dom';
import { apiEnqueue } from '@/api/client';
import type { CollectRequest, SourceEntityStatus } from '@/api/types';
import { humanizeJobId } from '@/features/workflow/jobLabel';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { notificationCloseButtonProps, showApiError, showDone } from '@/shared/ui/notify';
import { readerOf } from './model';

/** What "Read now" reads. */
const UsualDays = 7;

export interface CollectControl {
  /** The item whose read is being put into the queue. */
  readonly collectingId: number | null;
  readonly collect: (id: number, from?: string) => void;
}

/**
 * "Read now" and "Read from ...": the read itself is a background job, the page only puts it into the queue (`202` with a job number).
 * ⛔ F294: a gap is closed from its start; the usual seven days left an older one open after a successful read.
 * F391: an item that a calculation reads is read by the synchronisation of that calculation, for the months of its projects.
 */
export function useCollect(entities: readonly SourceEntityStatus[] | undefined): CollectControl {
  const session = useSession();
  const navigate = useNavigate();

  const mutation = useMutation({
    mutationFn: ({ id, from }: { id: number; from: string | undefined }) => {
      const entity = entities?.find((item) => item.id === id);
      const reader = entity === undefined ? null : readerOf(entity);
      if (reader?.kind === 'Calculation' && reader.id !== null) return apiEnqueue(`/api/v1/calc-subjects/${String(reader.id)}/sync`);

      const to = new Date();

      return apiEnqueue(`/api/v1/sources/${id}/collect`, {
        fromUtc: from ?? new Date(to.getTime() - UsualDays * 24 * 60 * 60 * 1000).toISOString(),
        toUtc: to.toISOString(),
      } satisfies CollectRequest);
    },
    onSuccess: (job) => {
      // ⛔ The human-readable form, not the `jobId` itself.
      const message = t('sources.queued', { job: humanizeJobId(job.jobId) });

      // ⚠ Toasts live OUTSIDE `RouterProvider` (`App.tsx`), so `Link` there has no context - navigation goes through this page's
      // `navigate`. Without `System.ViewHealth` the link is a path to a 403.
      if (!can(session.data, 'System.ViewHealth')) {
        showDone(message);
        return;
      }

      const to = `/admin/jobs?id=${encodeURIComponent(job.jobId)}`;
      const id = notifications.show({
        color: 'statusSuccess',
        closeButtonProps: notificationCloseButtonProps,
        message: (
          <Stack gap="xs">
            <Text size="sm">{message}</Text>
            <Anchor
              href={to}
              size="sm"
              onClick={(event) => {
                event.preventDefault();
                notifications.hide(id);
                navigate(to);
              }}
            >
              {t('registries.impact.openJob')}
            </Anchor>
          </Stack>
        ),
      });
    },
    // ⛔ `X-08`: not `error.message` - the server's raw `detail` without `messageKey`.
    onError: showApiError,
  });

  return {
    collectingId: mutation.isPending ? mutation.variables.id : null,
    collect: (id, from) => mutation.mutate({ id, from }),
  };
}
