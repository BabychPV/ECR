import type { JSX } from 'react';

/**
 * A 24×24 outline icon (the same look as `Icon` of the document tree).
 * ⚠ A copy of our own, not an import from `features/grid/TableNavigator`: a static import
 * would pull the whole document tree module into the constructor route (budget `D-132`).
 */
export function CtorIcon({ path, size = 16 }: { readonly path: string; readonly size?: number }): JSX.Element {
  return (
    <svg
      width={size}
      height={size}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.75}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <path d={path} />
    </svg>
  );
}
