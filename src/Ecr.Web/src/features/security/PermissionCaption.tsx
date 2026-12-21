import type { JSX } from 'react';
import { TwoLine } from '@/shared/ui/TwoLine';
import { permissionLabel } from './permissionLabel';

/**
 * Permission caption: the name on top, the code muted beneath it (`U-11`).
 *
 * ⚠ A separate component, not two `TwoLine` calls in place: the same permission
 * is captioned in TWO places on one screen — as the matrix column header and
 * as the checkbox in the role creation form. Two independent captions would diverge exactly
 * as status captions already diverged (`#440`: a name in the table, the
 * server code in the dropdown).
 *
 * ⛔ The second line is not drawn when it is verbatim equal to the first. This happens
 * precisely in the fallback — a permission not yet in the string catalog, and
 * `permissionLabel` returns the code itself. Showing the same code twice in a row is
 * not "the code stays accessible", it is noise, and on 41 columns it would double.
 */
export function PermissionCaption({ code }: { readonly code: string }): JSX.Element {
  const label = permissionLabel(code);

  return (
    <TwoLine
      primary={label}
      {...(label === code ? {} : { secondary: code })}
      mono
      title={code}
    />
  );
}
