import type { JSX } from 'react';
import { ListsPage } from '@/features/permits/lists/ListsPage';

/** Permit pick lists (`/admin/permits/lists`, PM-08d): list, drawer with values, opening the registry/type. */
export function PermitListsPage(): JSX.Element {
  return <ListsPage />;
}