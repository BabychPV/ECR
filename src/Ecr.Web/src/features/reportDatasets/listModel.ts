import { localized } from '@/shared/i18n/localized';
import type { ReportDatasetListItem } from './api';

/** Dataset state in the list: what reports read now and whether there is an unpublished edit. */
export type DatasetListState = 'inactive' | 'draftOnly' | 'publishedWithDraft' | 'published';

/** List row state. A disabled dataset — first: reports must no longer read its view. */
export function datasetState(item: ReportDatasetListItem): DatasetListState {
  if (!item.isActive) {
    return 'inactive';
  }

  if (item.publishedRevision === null) {
    return 'draftOnly';
  }

  return item.hasDraft ? 'publishedWithDraft' : 'published';
}

/**
 * Dataset name in the user's language; empty — we show the code.
 *
 * ⛔ The dataset name comes as a FLAT dictionary `{ en: "…" }`, not `{ values: … }` like the columns
 * `…L10n`. `localized(name)` directly silently gave an empty string, and the list with the editor
 * heading showed the code instead of the name (found by `reportDatasetsLive.spec.ts`).
 */
export function datasetTitle(name: Readonly<Record<string, string>> | null | undefined, code: string): string {
  const text = localized({ values: name ?? null });
  return text.length > 0 ? text : code;
}

/**
 * Row action: a dataset that was never published — delete; a published one — to archive; an archived one — nothing.
 */
export function lifecycleAction(item: ReportDatasetListItem): 'delete' | 'archive' | null {
  if (!item.isActive) {
    return null;
  }

  return item.publishedRevision === null ? 'delete' : 'archive';
}

/** Dataset view name — what the report author writes in `SELECT`. */
export function datasetViewName(item: ReportDatasetListItem): string {
  return `rpt.ds_${item.code}`;
}

/** List filter by the search string: code, name in any language, consumer, source templates. An empty string — all. */
export function filterDatasets(
  all: readonly ReportDatasetListItem[],
  needle: string,
  showArchived = true,
): ReportDatasetListItem[] {
  // Archived (retired) ones are hidden until the «archived» filter is enabled.
  const items = showArchived ? all : all.filter((item) => item.isActive);
  const wanted = needle.trim().toLocaleLowerCase();
  if (wanted.length === 0) {
    return [...items];
  }

  return items.filter((item) =>
    [item.code, ...Object.values(item.name), item.consumer ?? '', ...item.templates].some((text) =>
      text.toLocaleLowerCase().includes(wanted),
    ),
  );
}
