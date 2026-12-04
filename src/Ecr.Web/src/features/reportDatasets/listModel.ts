import type { ReportDatasetListItem } from './api';

/** Стан набору в переліку: що зараз читають звіти і чи є неопублікована правка. */
export type DatasetListState = 'inactive' | 'draftOnly' | 'publishedWithDraft' | 'published';

/** Стан рядка переліку. Вимкнений набір — насамперед: його вʼюху звіти вже не мають читати. */
export function datasetState(item: ReportDatasetListItem): DatasetListState {
  if (!item.isActive) {
    return 'inactive';
  }

  if (item.publishedRevision === null) {
    return 'draftOnly';
  }

  return item.hasDraft ? 'publishedWithDraft' : 'published';
}

/** Імʼя вʼюхи набору — те, що пише автор звіту в `SELECT`. */
export function datasetViewName(item: ReportDatasetListItem): string {
  return `rpt.ds_${item.code}`;
}

/** Відбір переліку за рядком пошуку: код, назва будь-якою мовою, споживач, шаблони джерел. Порожній рядок — усі. */
export function filterDatasets(items: readonly ReportDatasetListItem[], needle: string): ReportDatasetListItem[] {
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
