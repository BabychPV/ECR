import { localized } from '@/shared/i18n/localized';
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

/**
 * Назва набору мовою користувача; порожня — показуємо код.
 *
 * ⛔ Назва набору приходить ПЛОСКИМ словником `{ en: "…" }`, а не `{ values: … }`, як колонки
 * `…L10n`. `localized(name)` напряму тихо давав порожній рядок, і перелік із заголовком
 * редактора показували код замість назви (знайшов `reportDatasetsLive.spec.ts`).
 */
export function datasetTitle(name: Readonly<Record<string, string>> | null | undefined, code: string): string {
  const text = localized({ values: name ?? null });
  return text.length > 0 ? text : code;
}

/**
 * Дія над рядком: набір, що ніколи не публікувався, — видалити; опублікований — в архів; архівний — нічого.
 */
export function lifecycleAction(item: ReportDatasetListItem): 'delete' | 'archive' | null {
  if (!item.isActive) {
    return null;
  }

  return item.publishedRevision === null ? 'delete' : 'archive';
}

/** Імʼя вʼюхи набору — те, що пише автор звіту в `SELECT`. */
export function datasetViewName(item: ReportDatasetListItem): string {
  return `rpt.ds_${item.code}`;
}

/** Відбір переліку за рядком пошуку: код, назва будь-якою мовою, споживач, шаблони джерел. Порожній рядок — усі. */
export function filterDatasets(
  all: readonly ReportDatasetListItem[],
  needle: string,
  showArchived = true,
): ReportDatasetListItem[] {
  // Архівні (виведені з ужитку) приховані, доки не ввімкнено фільтр «архівні».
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
