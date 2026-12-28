import { Suspense, type JSX } from 'react';
import { inProjects, isRecalcActive, isRecentlyFinished } from './recalcProgress';
import { useProjectRecalcProgress } from './useProjectRecalcProgress';
import { lazyPart, PanelNotLoaded } from '@/shared/ui/lazyPart';

/** Banner markup as a separate chunk (`D-132`): loaded only when there is something to show. */
const ProjectRecalcBanner = lazyPart(async () => ({
  default: (await import('./ProjectRecalcBanner')).ProjectRecalcBanner,
}), PanelNotLoaded);

/**
 * ✎ UAT recalc-progress (08.11): the place for the recalculation progress banner on the page. The state request itself is static and
 * cheap (the same cache key as the banner's), while the banner markup loads via `import()` only when a recalculation
 * is running or has just finished.
 *
 * ⚠ Without this the page (and each of its tests) would pull the banner chunk every time, even when there are no recalculations; in tests
 * it arrived after the environment was torn down ("Vite module runner has been closed").
 */
export function ProjectRecalcBannerSlot({
  projectId,
  onlyProjects,
}: {
  readonly projectId: number | null;
  /** See `ProjectRecalcBanner.onlyProjects`; without it — as before, all query rows. */
  readonly onlyProjects?: readonly number[] | undefined;
}): JSX.Element | null {
  const { items } = useProjectRecalcProgress(projectId);
  const now = Date.now();

  if (!inProjects(items, onlyProjects).some((item) => isRecalcActive(item) || isRecentlyFinished(item, now))) {
    return null;
  }

  return (
    <Suspense fallback={null}>
      <ProjectRecalcBanner projectId={projectId} onlyProjects={onlyProjects} />
    </Suspense>
  );
}
