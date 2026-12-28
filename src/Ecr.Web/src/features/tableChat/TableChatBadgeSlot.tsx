import { lazy, Suspense, type ComponentProps, type JSX } from 'react';
import { loadTwice } from '@/shared/ui/partFailures';

const load = () => import('./TableChatBadge');

// ⛔ Grid chunk budget (PSS-20): the badge shows counters the header button publishes after a request of its own. It could not be loaded, twice -
// no badge; the header button opens the same chat.
const Badge = lazy(() =>
  loadTwice(load).then(
    (module) => ({ default: module.TableChatBadge }),
    () => ({ default: () => null }),
  ),
);

/** The chat counters in a table title (`TableChatBadge`). */
export function TableChatBadge(props: ComponentProps<typeof import('./TableChatBadge')['TableChatBadge']>): JSX.Element {
  return (
    <Suspense fallback={null}>
      <Badge {...props} />
    </Suspense>
  );
}
