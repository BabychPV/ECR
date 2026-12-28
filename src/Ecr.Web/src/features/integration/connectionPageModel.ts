/**
 * The tabs of a connection (F294: mock-up `sources-2812`) - pure logic, without React. The addresses `?tab=entities|schedule|events|connection`
 * are from before and go on working.
 */
export type ConnectionTab = 'entities' | 'runs' | 'notApplied' | 'schedule' | 'events' | 'connection';

/**
 * Visible tabs by rights. ⛔ Without `Integration.Manage` there are no items and events, without `Integration.EditSchedule` no schedules (the
 * server requires it for the list too). What is read comes first: the daily work is there; with view only it is the connection itself.
 */
export function connectionTabs(rights: { readonly canView: boolean; readonly canSchedule: boolean }): ConnectionTab[] {
  return [
    ...(rights.canView ? (['entities'] as const) : (['connection'] as const)),
    'runs' as const,
    'notApplied' as const,
    ...(rights.canSchedule ? (['schedule'] as const) : []),
    ...(rights.canView ? (['events', 'connection'] as const) : []),
  ];
}
