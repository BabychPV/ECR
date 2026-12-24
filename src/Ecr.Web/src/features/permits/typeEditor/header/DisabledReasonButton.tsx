import { useId, type JSX, type ReactNode } from 'react';
import { Button, Tooltip } from '@mantine/core';

export interface DisabledReasonButtonProps {
  readonly children: ReactNode;
  readonly onClick: () => void;
  /** Why the button does nothing now; empty - the button is active. */
  readonly reason: string;
  readonly variant?: 'filled' | 'default' | 'subtle' | undefined;
  readonly ariaLabel?: string | undefined;
  readonly ariaExpanded?: boolean | undefined;
}

/**
 * A button that stays focusable when it cannot act: it is `aria-disabled`, a click does nothing, and the reason is
 * both the tooltip and the accessible description. A native `disabled` button cannot take focus, so keyboard users
 * would never learn why it is off.
 */
export function DisabledReasonButton({ children, onClick, reason, variant = 'default', ariaLabel, ariaExpanded }: DisabledReasonButtonProps): JSX.Element {
  const id = useId();
  const off = reason !== '';
  return (
    <>
      <Tooltip label={reason} disabled={!off} events={{ hover: true, focus: true, touch: true }} withArrow>
        <Button
          size="xs"
          variant={variant}
          {...(off ? { 'data-disabled': true, 'aria-disabled': true, 'aria-describedby': id } : {})}
          {...(ariaLabel === undefined ? {} : { 'aria-label': ariaLabel })}
          {...(ariaExpanded === undefined ? {} : { 'aria-expanded': ariaExpanded })}
          onClick={off ? (event) => event.preventDefault() : onClick}
        >
          {children}
        </Button>
      </Tooltip>
      {off && (
        <span id={id} className="ph-sr">
          {reason}
        </span>
      )}
    </>
  );
}
