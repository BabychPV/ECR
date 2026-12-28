import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/**
 * The connection form — behind `import()`.
 *
 * ⚠ The `/admin/sources` route budget (`D-132`, 250 KB gzip): a static import
 * of the form (`Select`, `NumberInput`) took the route to 252.3 KB. The form is opened
 * rarely, so waiting for its first show is cheaper than dragging it in with every
 * screen opening.
 */
export const DataSourceFormModal = lazyPart(() =>
  import('./DataSourceFormModal').then((module) => ({ default: module.DataSourceFormModal })), DialogNotLoaded);

/**
 * The connection drawer's schedules tab — behind `import()` for the same reason:
 * the schedule editor (`CollectionScheduleTab`, cron parsing) is needed only by
 * whoever opened the tab.
 */
export const DataSourceScheduleTab = lazyPart(() =>
  import('./DataSourceScheduleTab').then((module) => ({ default: module.DataSourceScheduleTab })),
);

/**
 * The collection entities tab (`FR-13.11`) — behind `import()` for the same reason:
 * the catalog form and the reference choice are needed only by whoever opened it.
 */
export const SourceEntitiesTab = lazyPart(() =>
  import('./SourceEntitiesTab').then((module) => ({ default: module.SourceEntitiesTab })),
);

/**
 * The "PI events" tab (HSE301 A6) — behind `import()` for the same reason: the events table, mappings and the mapping form
 * are needed only by whoever opened it, and do not go into the sources page chunk (still less into `DocumentPage`).
 */
export const SourceEventsTab = lazyPart(() =>
  import('@/features/sources/SourceEventsTab').then((module) => ({ default: module.SourceEventsTab })),
);
