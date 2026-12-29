import { Suspense, useState, type JSX } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { MethodologyPublicationDiff, PublishMethodologyRequest } from '@/api/types';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { showDone } from '@/shared/ui/notify';
import { publishMethodologyVersion } from './api';
import { showPublishError } from './publishError';
import { lazyPart } from '@/shared/ui/lazyPart';

const PublishVersionDialogs = lazyPart(async () => ({
  default: (await import('./PublishVersionDialogs')).PublishVersionDialogs,
}));

export interface PublishVersionFlow {
  /** Opens the version publication dialog. */
  readonly open: (versionId: number) => void;
  /** Dialogs (publication and results diff) — insert into the page tree. */
  readonly dialogs: JSX.Element;
}

/**
 * Methodology version publication: a reason and date dialog, the call and display of the results
 * diff. Shared by the versions page and the script page.
 *
 * ⛔ The reason and date are mandatory on the server (`ECR-CALC-0422`, FR-14.7); the button is
 * disabled while they are empty — not out of politeness, but so as not to lead to a guaranteed
 * failure. The prohibition itself remains in the domain.
 *
 * ⛔ A diff of RESULTS, not of formula text (FR-9.6): a changed expression row says
 * nothing, an emission changed by 4% says everything.
 */
export function usePublishVersion(
  methodologyId: number,
  onPublished?: (versionId: number) => void,
): PublishVersionFlow {
  const queryClient = useQueryClient();
  const [publishing, setPublishing] = useState<{ versionId: number } | null>(null);
  const [publishReason, setPublishReason] = useState('');
  const [publishEffectiveFrom, setPublishEffectiveFrom] = useState('');
  const [publishDiff, setPublishDiff] = useState<MethodologyPublicationDiff | null>(null);

  const publish = useMutation({
    mutationFn: () =>
      publishMethodologyVersion(methodologyId, publishing?.versionId ?? 0, {
        changeReason: publishReason,
        // ⚠ `date`, not `Date`: `toISOString()` goes through UTC and in the evening
        // shifts the date a day back.
        effectiveFrom: publishEffectiveFrom,
      } satisfies PublishMethodologyRequest),
    onSuccess: async (diff) => {
      const publishedId = publishing?.versionId ?? 0;
      await queryClient.invalidateQueries({
        queryKey: queryKeys.methodologies.versionsOf(methodologyId),
      });
      // A publication adds bindings (some of them switched off): the list is out of date, and the summary compares them with the script now in force.
      void queryClient.invalidateQueries({ queryKey: queryKeys.methodologies.bindings(methodologyId) });
      setPublishing(null);
      setPublishReason('');
      setPublishEffectiveFrom('');
      setPublishDiff(diff);
      showDone(t('methodologies.published'));
      onPublished?.(publishedId);
    },

    // ⚠ Publication fails with a list of specific problems — no golden
    // test (FR-9.12), an unoccupied date, a formula cycle etc. (`ECR-CALC-0422`,
    // `ECR-CALC-0409`). `showPublishError` shows the server's failure TEXT, not a
    // generalized "failed". ⚠ F-15/B-12: under the title — the list of problems.
    onError: showPublishError,
  });

  const publishLoading = usePendingLoading(publish.isPending);

  // ⚠ Dialogs are behind `import()` (`D-132`); the chunk loads at the first "Publish" and then stays mounted,
  // so that closing has an animation, as before.
  const [armed, setArmed] = useState(false);

  const dialogs = (
    <>
      {armed || publishing !== null || publishDiff !== null ? (
        <Suspense fallback={null}>
          <PublishVersionDialogs
            methodologyId={methodologyId}
            publishing={publishing}
            publishReason={publishReason}
            publishEffectiveFrom={publishEffectiveFrom}
            publishDiff={publishDiff}
            publishLoading={publishLoading}
            isPending={publish.isPending}
            onReason={setPublishReason}
            onEffectiveFrom={setPublishEffectiveFrom}
            onClosePublishing={() => setPublishing(null)}
            onCloseDiff={() => setPublishDiff(null)}
            onPublish={() => publish.mutate()}
          />
        </Suspense>
      ) : null}
    </>
  );

  return {
    open: (versionId) => {
      setArmed(true);
      setPublishing({ versionId });
    },
    dialogs,
  };
}
