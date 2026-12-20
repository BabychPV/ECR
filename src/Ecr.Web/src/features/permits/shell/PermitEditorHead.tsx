import { useEffect, useRef, type JSX, type ReactNode } from 'react';
import { Anchor, Text, Title } from '@mantine/core';
import { Link } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { RouteHeadingClass } from '@/shared/theme/routeHeading';
import { announceRoute } from '@/shared/ui/RouteAnnouncer';
import { permitStates, permitStateLabel, permitStateStep } from './permitStatus';
import './permitsShell.css';

/**
 * Status line Draft → Active → Expired (`E.Stepper` of the mockup). The current step — `aria-current="step"`;
 * an unknown state highlights none.
 */
export function PermitStateStepper({ state }: { readonly state: string }): JSX.Element {
  const current = permitStateStep(state);

  return (
    <ol className="pm-stepper" aria-label={t('permits.state.aria')}>
      {permitStates.map((step, index) => (
        <li key={step} aria-current={index === current ? 'step' : undefined}>
          {permitStateLabel(step)}
        </li>
      ))}
    </ol>
  );
}

export interface PermitEditorHeadProps {
  /** The "← Back to …" link (`label` — the whole caption). */
  readonly back: { readonly label: string; readonly href: string };
  /** Page heading: permit number, type or binding name. */
  readonly title: string;
  /** A number/code is read as code — in a monospace font. */
  readonly mono?: boolean | undefined;
  /** The line under the heading: "Water discharge permit · Central processing facility". */
  readonly subtitle?: string | undefined;
  /** The state badge alongside (e.g. `PermitStateBadge`). */
  readonly badge?: ReactNode;
  /** The status line or any state row ("Saved 12:03"). */
  readonly progress?: ReactNode;
  /** Action buttons on the right. */
  readonly actions?: ReactNode;
}

/**
 * Header of the permit / type / binding editor (mockup `.editor-head`): back, heading, subheading,
 * badge, status line and actions. The heading is the single `h1`; like `PageHeader`, it is announced to the screen reader
 * on screen open and takes focus if nobody has taken it yet (`tabIndex={-1}` — not a Tab stop).
 */
export function PermitEditorHead({
  back,
  title,
  mono = false,
  subtitle,
  badge,
  progress,
  actions,
}: PermitEditorHeadProps): JSX.Element {
  const heading = useRef<HTMLHeadingElement>(null);

  useEffect(() => {
    announceRoute(title);
  }, [title]);

  useEffect(() => {
    const active = document.activeElement;
    // We do not take away the focus the person has already set themselves.
    if (active === null || active === document.body || active === document.documentElement) {
      heading.current?.focus({ preventScroll: true });
    }
  }, []);

  const hasContext = badge !== undefined || progress !== undefined || actions !== undefined;

  return (
    <header className="pm-editor-head">
      <div className="pm-eh-title">
        <Anchor component={Link} to={back.href} size="sm">
          {`← ${back.label}`}
        </Anchor>
        <Title
          order={1}
          size="h3"
          ref={heading}
          tabIndex={-1}
          className={RouteHeadingClass}
          {...(mono ? { ff: 'monospace' } : {})}
        >
          {title}
        </Title>
        {subtitle !== undefined && (
          <Text size="sm" c="dimmed">
            {subtitle}
          </Text>
        )}
      </div>
      {hasContext && (
        <div className="pm-eh-ctx">
          {badge}
          {progress}
          {actions}
        </div>
      )}
    </header>
  );
}
