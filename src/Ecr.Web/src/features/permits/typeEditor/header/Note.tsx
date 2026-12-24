import type { JSX, KeyboardEventHandler, ReactNode } from 'react';

export interface NoteProps {
  readonly tone: 'warning' | 'error';
  /** `alert` is read out at once; `status` waits for a pause. The wrapper of a library alert cannot change its role. */
  readonly role: 'alert' | 'status';
  readonly children: ReactNode;
  readonly title?: string | undefined;
  readonly ariaLabel?: string | undefined;
  readonly className?: string | undefined;
  readonly onKeyDown?: KeyboardEventHandler<HTMLDivElement> | undefined;
}

/** A coloured note in the colours of the theme's status palette (light and dark text colours are the theme's own). */
export function Note({ tone, role, children, title, ariaLabel, className, onKeyDown }: NoteProps): JSX.Element {
  return (
    <div
      className={className === undefined ? 'ph-box' : `ph-box ${className}`}
      data-tone={tone}
      role={role}
      aria-label={ariaLabel}
      onKeyDown={onKeyDown}
    >
      {title !== undefined && <b className="ph-box-title">{title}</b>}
      {children}
    </div>
  );
}
