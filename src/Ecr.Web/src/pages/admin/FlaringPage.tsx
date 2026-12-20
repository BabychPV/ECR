import type { JSX } from 'react';
import { Navigate, useLocation } from 'react-router-dom';
import { routes } from '@/app/routes';

/**
 * Former «Flares» screen (`/admin/flaring`) — now only a redirect to «External calculations» (✎ integ-calc-pi-4):
 * `?q=`, `?state=`, `?panel=subject-<id>` are carried over as is, so bookmarks and links do not break.
 */
export function FlaringPage(): JSX.Element {
  const { search } = useLocation();
  return <Navigate to={`${routes.adminExternalCalculations.path}${search}`} replace />;
}
