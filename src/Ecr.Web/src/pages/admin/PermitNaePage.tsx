import type { JSX } from 'react';
import { NaeStructurePage } from '@/features/permits/nae/NaeStructurePage';

/** NAE structure (`/admin/permits/nae`): tree region › district › site › equipment › NAE, node panel. */
export function PermitNaePage(): JSX.Element {
  return <NaeStructurePage />;
}
