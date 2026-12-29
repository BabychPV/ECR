import type { JSX } from 'react';
import { Alert } from '@mantine/core';
import { t } from '@/shared/i18n';
import { formatDateTime24 } from '@/shared/format/datetime';
import type { ReportDatasetListItem } from './api';

/** When the report views behind the data are being rebuilt, or their last rebuild did not finish; both empty - they are current. */
export interface ViewsRebuild {
  readonly viewsRebuildingSince?: string | null;
  readonly viewsRebuildFailedAt?: string | null;
}

/** The preview of one dataset: its rows come from views that are behind (F336). The answer is as old as the rows it stands above. */
export function PreviewRebuildNotice({ state }: { readonly state: ViewsRebuild }): JSX.Element | null {
  if (state.viewsRebuildingSince) {
    return (
      <Alert color="statusInfo" data-views-rebuilding="">
        {t('reportDatasets.preview.viewsRebuilding', { time: formatDateTime24(state.viewsRebuildingSince) })}
      </Alert>
    );
  }

  return state.viewsRebuildFailedAt ? (
    <Alert color="statusWarning" data-views-rebuild-failed="">
      {t('reportDatasets.preview.viewsRebuildFailed', { time: formatDateTime24(state.viewsRebuildFailedAt) })}
    </Alert>
  ) : null;
}

/** The list of datasets: which of them read views that are behind. The state comes with the list, there is no request of its own. */
export function ListRebuildNotice({ items }: { readonly items: readonly ReportDatasetListItem[] }): JSX.Element | null {
  const rebuilding = items.filter((item) => item.viewsRebuildingSince);
  const failed = items.filter((item) => !item.viewsRebuildingSince && item.viewsRebuildFailedAt);
  // ISO instants of one form: the order of the text is the order of time.
  const since = rebuilding.map((item) => item.viewsRebuildingSince ?? '').sort()[0];
  const failedAt = failed
    .map((item) => item.viewsRebuildFailedAt ?? '')
    .sort()
    .at(-1);
  if (since === undefined && failedAt === undefined) {
    return null;
  }

  return (
    <>
      {since !== undefined && (
        <Alert color="statusInfo" data-views-rebuilding="">
          {t('reportDatasets.views.rebuilding', { time: formatDateTime24(since), codes: codesOf(rebuilding) })}
        </Alert>
      )}
      {failedAt !== undefined && (
        <Alert color="statusWarning" data-views-rebuild-failed="">
          {t('reportDatasets.views.rebuildFailed', { time: formatDateTime24(failedAt), codes: codesOf(failed) })}
        </Alert>
      )}
    </>
  );
}

function codesOf(items: readonly ReportDatasetListItem[]): string {
  return items.map((item) => item.code).join(', ');
}
