import type { JSX } from 'react';
import { Navigate, useLocation } from 'react-router-dom';
import { routes } from '@/app/routes';

/**
 * Колишній екран «Факели» (`/admin/flaring`) — тепер лише редирект на «Зовнішні розрахунки» (✎ integ-calc-pi-4):
 * `?q=`, `?state=`, `?panel=subject-<id>` переносяться як є, тож закладки й посилання не ламаються.
 */
export function FlaringPage(): JSX.Element {
  const { search } = useLocation();
  return <Navigate to={`${routes.adminExternalCalculations.path}${search}`} replace />;
}
