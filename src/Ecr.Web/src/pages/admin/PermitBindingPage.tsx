import type { JSX } from 'react';
import { BindingDetailView } from '@/features/permits/bindingsPages/BindingDetailView';

/** Sheet binding to a permit (`/admin/permits/bindings/:id`, mockup §6): column mapping, read-only. */
export function PermitBindingPage(): JSX.Element {
  return <BindingDetailView />;
}
