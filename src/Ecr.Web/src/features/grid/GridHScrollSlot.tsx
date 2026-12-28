import { lazy, Suspense, type JSX } from 'react';
import type { GridHScrollProps } from './GridHScroll';
import './gridHScroll.css';
import { loadTwice } from '@/shared/ui/partFailures';

const load = () => import('./GridHScroll');

/** The empty track: what the bar itself draws while there is no table to scroll. */
function EmptyTrack(): JSX.Element {
  return (
    <div className="ecr-hscroll-wrap">
      <div className="ecr-hscroll-rail" aria-hidden="true" data-scrollable="false" />
    </div>
  );
}

// ⛔ Grid chunk budget (PSS-20): the bar has nothing to do before the table is drawn, and it is asked for with the workspace, before the rows are. It
// could not be loaded, twice - the track stays empty; the wheel and the arrows scroll the table as ever.
const Bar = lazy(() =>
  loadTwice(load).then(
    (module) => ({ default: module.GridHScroll }),
    () => ({ default: EmptyTrack }),
  ),
);

/** The horizontal scroll of the table (`GridHScroll`); until it is loaded, its empty track in the same place and of the same size. */
export function GridHScroll(props: GridHScrollProps): JSX.Element {
  return (
    <Suspense fallback={<EmptyTrack />}>
      <Bar {...props} />
    </Suspense>
  );
}
