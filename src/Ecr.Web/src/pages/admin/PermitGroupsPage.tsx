import type { JSX } from 'react';
import { GroupsPage } from '@/features/permits/groups/GroupsPage';

/** Permit type groups (`/admin/permits/groups`): list, create/edit drawer, composition. */
export function PermitGroupsPage(): JSX.Element {
  return <GroupsPage />;
}
