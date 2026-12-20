import { cloneElement, type JSX, type MouseEvent, type ReactElement } from 'react';
import { Hint } from '@/shared/ui/Hint';

/** Button props that `DisabledReason` replaces while the action is unavailable. */
interface BlockableProps {
  readonly 'data-disabled'?: boolean | undefined;
  readonly 'aria-disabled'?: boolean | 'true' | 'false' | undefined;
  readonly onClick?: ((event: MouseEvent<HTMLElement>) => void) | undefined;
  /** Supplements `Hint` — the button's own description is kept. */
  readonly 'aria-describedby'?: string | undefined;
}

interface DisabledReasonProps {
  /** Why the action is unavailable now (already translated); `null` — available, the button as is. */
  readonly reason: string | null;
  /** The button (`Button`, `ActionIcon`) — WITHOUT its own `disabled`. */
  readonly children: ReactElement<BlockableProps>;
}

/**
 * An unavailable action with a "why" explanation.
 *
 * ⛔ `data-disabled` + `aria-disabled`, not `disabled` — the same technique as
 * in `SheetActions` ("an access level is required"): a disabled button gets
 * neither focus nor hover, and nobody would read the hint. Here the button stays
 * in the tab order, the reader hears "unavailable" together with the reason
 * (`aria-describedby` from `Hint`), and click and Enter/Space are suppressed — the action
 * handler is not called.
 */
export function DisabledReason({ reason, children }: DisabledReasonProps): JSX.Element {
  if (reason === null) return children;

  return (
    <Hint label={reason}>
      {cloneElement(children, {
        'data-disabled': true,
        'aria-disabled': 'true',
        onClick: (event: MouseEvent<HTMLElement>) => event.preventDefault(),
      })}
    </Hint>
  );
}
