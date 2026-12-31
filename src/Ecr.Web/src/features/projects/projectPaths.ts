/**
 * A project tab (`/projects/:id/<tab>`, layout 08.11). ✎ 24.11 (human decision "One template table"): the former
 * Settings is split into Templates (templates and approval) and General (current period, policy, time zone); the old
 * address `/projects/:id/settings` leads to Templates (`LegacyProjectTabRedirect`).
 */
export type ProjectTabId = 'periods' | 'templates' | 'lifecycle' | 'general' | 'stand-ins';

/** Tabs in display order. */
export const ProjectTabs: readonly ProjectTabId[] = ['periods', 'templates', 'lifecycle', 'general', 'stand-ins'];

/** Project tab address — the one place where it is composed. */
export function projectTabPath(projectId: number, tab: ProjectTabId): string {
  return `/projects/${String(projectId)}/${tab}`;
}
