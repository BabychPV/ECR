import { Suspense, type JSX } from 'react';
import { Skeleton } from '@mantine/core';
import { lazyPart, PanelNotLoaded } from '@/shared/ui/lazyPart';
import type { ReadScope } from './scope';

/* Both lists are asked for only in their tab, so they are not in the chunk of the route (`D-132`). */
const Runs = lazyPart(async () => ({ default: (await import('../CollectionRunsPanel')).CollectionRunsPanel }), PanelNotLoaded);
const NotApplied = lazyPart(async () => ({ default: (await import('../CoverageEventsPanel')).CoverageEventsPanel }), PanelNotLoaded);

export function RunsPane({ scope }: { readonly scope: ReadScope }): JSX.Element {
  return (
    <Suspense fallback={<Skeleton h={240} />}>
      <Runs scope={scope} />
    </Suspense>
  );
}

export function NotAppliedPane({ scope }: { readonly scope: ReadScope }): JSX.Element {
  return (
    <Suspense fallback={<Skeleton h={240} />}>
      <NotApplied scope={scope} />
    </Suspense>
  );
}
