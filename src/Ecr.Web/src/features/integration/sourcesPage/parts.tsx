import { useEffect, useRef, type JSX, type ReactNode } from 'react';

/** Small pieces of the Sources page that several of its panes draw. */

type Tone = 'warning' | 'danger' | 'muted';

export function Tag({ tone, children, ...rest }: { readonly tone?: Tone; readonly children: ReactNode; readonly title?: string }): JSX.Element {
  return (
    <span className="ecr-src-tag" data-tone={tone} {...rest}>
      {children}
    </span>
  );
}

/** A line with a coloured left edge above what it is about. */
export function Notice({
  tone,
  action,
  children,
  ...rest
}: {
  readonly tone?: 'danger' | 'info';
  readonly action?: ReactNode;
  readonly children: ReactNode;
}): JSX.Element {
  return (
    <div className="ecr-src-banner" data-tone={tone} {...rest}>
      <p>{children}</p>
      {action}
    </div>
  );
}

/**
 * The heading of the right side. ⛔ WCAG 2.4.3: the link that opened this pane may have gone with the pane before it, and the focus falls on
 * `body`; then the heading takes it. On opening the page the heading of the page has it (`PageHeader`).
 */
export function PaneHeading({ children }: { readonly children: ReactNode }): JSX.Element {
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    if (paneShown && (document.activeElement === null || document.activeElement === document.body)) heading.current?.focus();
    paneShown = true;
  }, []);

  return (
    <h2 ref={heading} tabIndex={-1}>
      {children}
    </h2>
  );
}

let paneShown = false;

/** The page was left: the next pane is the first one again. */
export function forgetPane(): void {
  paneShown = false;
}

/** Three dots of the "More actions" button. */
export function MoreGlyph(): JSX.Element {
  return (
    <svg width="14" height="4" viewBox="0 0 14 4" aria-hidden="true">
      <g fill="currentColor">
        <circle cx="2" cy="2" r="1.5" />
        <circle cx="7" cy="2" r="1.5" />
        <circle cx="12" cy="2" r="1.5" />
      </g>
    </svg>
  );
}
