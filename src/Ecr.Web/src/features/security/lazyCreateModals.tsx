import { Suspense, type ComponentProps, type JSX } from 'react';
import type { CreateRoleModal } from './CreateRoleModal';
import type { CreateUserModal } from './CreateUserModal';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/*
 * "New role" and "New user" — lazy chunks (D-132, route budget of `SecurityPage`): the user
 * form pulls in `Select`/`MultiSelect`/`PasswordInput`, the role form — `Checkbox`/`ScrollArea`
 * and `LocalizedInput`, and they are needed only after a click.
 *
 * ⚠ The wrappers are ALWAYS mounted, like the static dialogs before them: a closed Mantine `Modal` draws nothing,
 * so the page markup is the same, and the chunk loads together with the page.
 *
 * ⛔ WCAG 2.4.3: the "New role"/"New user" button is remembered by the WRAPPER's `useRestoreFocus`. Mantine's `returnFocus`
 * catches the opener only on the `opened` false → true transition inside a mounted `Modal`;
 * a click before the chunk arrived mounts the dialog already open, and after closing focus fell to
 * `BODY`. When the chunk is already there, both return to the same button.
 */
const CreateRoleModalChunk = lazyPart(async () => ({
  default: (await import('./CreateRoleModal')).CreateRoleModal,
}), DialogNotLoaded);

const CreateUserModalChunk = lazyPart(async () => ({
  default: (await import('./CreateUserModal')).CreateUserModal,
}), DialogNotLoaded);

/** `CreateRoleModal` as a lazy chunk. */
export function LazyCreateRoleModal(props: ComponentProps<typeof CreateRoleModal>): JSX.Element {
  useRestoreFocus(props.opened);

  return (
    <Suspense fallback={null}>
      <CreateRoleModalChunk {...props} />
    </Suspense>
  );
}

/** `CreateUserModal` as a lazy chunk. */
export function LazyCreateUserModal(props: ComponentProps<typeof CreateUserModal>): JSX.Element {
  useRestoreFocus(props.opened);

  return (
    <Suspense fallback={null}>
      <CreateUserModalChunk {...props} />
    </Suspense>
  );
}
