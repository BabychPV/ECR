import type { JSX } from 'react';
import { Link } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { permitSheetBindingsEnabled } from '../permitFeatures';
import { PermitTypesPermission } from '../permitRights';
import { PermitsPaths } from './permitPaths';
import './permitsShell.css';

/** The Permits section the person is on. */
export type PermitsSection = 'permits' | 'types' | 'lists' | 'groups' | 'bindings' | 'nae';

interface SubnavItem {
  readonly id: PermitsSection;
  readonly to: string;
  readonly label: () => string;
  /** The link is shown only with this right (like the route itself); without the field — with `Registry.View`. */
  readonly permission?: string;
}

// ⚠ Keys are literals in `t(...)` inside closures: the catalog guard (`EndpointCoverageTests`)
// reads them as text, it does not see a dynamic key.
const items: readonly SubnavItem[] = [
  { id: 'permits', to: PermitsPaths.permits, label: () => t('nav.permits') },
  { id: 'types', to: PermitsPaths.types, label: () => t('permits.types.title'), permission: PermitTypesPermission },
  { id: 'lists', to: PermitsPaths.lists, label: () => t('permits.lists.title') },
  { id: 'groups', to: PermitsPaths.groups, label: () => t('permits.groups.title') },
  { id: 'bindings', to: PermitsPaths.bindings, label: () => t('permits.bindings.title') },
  { id: 'nae', to: PermitsPaths.nae, label: () => t('permits.nae.title') },
];

/**
 * Link strip of the Permits section (layout `.pm-nav`): Permits · Permit types · Lists ·
 * Sheet bindings. The current section is `aria-current="page"`; everything else is plain links,
 * so they are reachable by Tab without any extra markup.
 *
 * PM-06b: a link the person cannot open (no route right) is not drawn — a viewer does not
 * see a section that always ends in a refusal. The current section always stays.
 */
export function PermitsSubnav({ current }: { readonly current: PermitsSection }): JSX.Element {
  const session = useSession();
  // PERMIT-USAGE item 1: "Sheet bindings" is hidden by a flag (the current section stays — they already arrived there by address).
  const bindings = permitSheetBindingsEnabled();
  const visible = items.filter(
    (item) =>
      item.id === current ||
      ((item.id !== 'bindings' || bindings) && (item.permission === undefined || can(session.data, item.permission))),
  );

  return (
    <nav className="pm-nav" aria-label={t('permits.nav.aria')}>
      {visible.map((item) => (
        <Link key={item.id} to={item.to} aria-current={item.id === current ? 'page' : undefined}>
          {item.label()}
        </Link>
      ))}
    </nav>
  );
}
