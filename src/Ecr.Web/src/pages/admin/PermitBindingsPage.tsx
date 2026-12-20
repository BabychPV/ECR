import type { JSX } from 'react';
import { BindingsListView } from '@/features/permits/bindingsPages/BindingsListView';

/**
 * Sheet bindings to permits (`/admin/permits/bindings`, mockup `screens-permits.js` §5). The list is assembled from
 * template versions in portions (see `BindingsListView`): there is no separate "all bindings" endpoint.
 */
export function PermitBindingsPage(): JSX.Element {
  return <BindingsListView />;
}
