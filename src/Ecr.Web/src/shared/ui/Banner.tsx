import type { JSX, ReactNode } from 'react';
import { Alert, Button, Group } from '@mantine/core';

/**
 * A strip with an action summary or a warning (`KIT.md` §6.4 `Banner`/`ResultBanner`,
 * directive №15 §2, layer 2).
 *
 * ⛔ What matters here is NOT color but ROLE. A screen reader announces `role="alert"` immediately,
 * interrupting what it was reading; `role="status"` - politely, in a pause. A strip
 * «Saved. Next: submit for approval» with the alert role cuts the person off
 * mid-sentence for news that can wait - and when EVERY strip behaves
 * like that, a real alarm is no longer heard. So the tone → role mapping
 * is given by a table in one place (`ToneRole` below), not scattered across
 * the calls.
 */
type BannerTone = 'info' | 'warning' | 'danger' | 'success';

interface BannerAction {
  readonly label: string;
  readonly onClick: () => void;

  /**
   * ⚠ Default is `default`, not `filled`: `L1` (§0 of the directive) allows
   * exactly one `primary` button per screen, and the strip has no right to take it -
   * it reports what has already happened.
   */
  readonly variant?: 'default' | 'subtle' | 'filled' | undefined;
}

interface BannerDismiss {
  /**
   * ⛔ The label is REQUIRED, and that is why «dismissing» is an object, not a pair
   * of independent props. Mantine draws the close button as just an icon; without
   * `aria-label` the screen reader announces it simply as «button», and the only way to remove
   * the strip becomes invisible to someone who cannot see the icon. A pair
   * `dismissable + dismissLabel` would allow forgetting the second prop without noticing.
   */
  readonly label: string;
  readonly onDismiss: () => void;
}

interface BannerProps {
  readonly tone?: BannerTone | undefined;
  readonly title?: string | undefined;
  readonly text?: ReactNode | undefined;
  readonly icon?: ReactNode | undefined;
  readonly actions?: readonly BannerAction[] | undefined;
  readonly dismiss?: BannerDismiss | undefined;
  readonly testId?: string | undefined;
}

/**
 * Tone → theme color.
 *
 * ⛔ No color literal: `statusError`/`statusWarning`/`statusSuccess` -
 * tuples from `shared/theme/theme.ts`, checked by `contrast.test.ts`. Bare
 * `red`/`orange` are forbidden by the linter (`W4.2`) precisely because nobody measured
 * their contrast in the dark theme.
 */
const ToneColor: Record<BannerTone, string> = {
  info: 'brand',
  warning: 'statusWarning',
  danger: 'statusError',
  success: 'statusSuccess',
};

/**
 * Tone → live region role.
 *
 * ⚠ The directive names two cases literally: `status` for `success`, `alert`
 * for `danger`. The rest is decided here and this is JUDGMENT, not a quote: `warning` -
 * a problem to know about now (we interrupt), `info` («awaiting action») -
 * news that can wait until a pause.
 */
const ToneRole: Record<BannerTone, 'status' | 'alert'> = {
  info: 'status',
  warning: 'alert',
  danger: 'alert',
  success: 'status',
};

/**
 * ⛔ `renderRoot`, not `role` as a prop. Mantine `Alert` sets `role="alert"`
 * AFTER spreading foreign props:
 *
 *     jsx(Box, { ...getStyles('root'), variant, ref, ...others, role: 'alert', … })
 *
 * so `<Alert role="status">` silently does nothing - the attribute stays
 * `alert`. This is not theory: the repository has already stepped on this
 * (`features/security/UserAccessEditor.tsx:260` - «⛔ NOT `<Alert>`: Mantine
 * sets `role="alert"` on it by default»), and there `Alert` had to be abandoned
 * entirely. `renderRoot` is the standard `Box` lever: Mantine hands us
 * the assembled root props, and our `role` comes AFTER them, so it wins.
 *
 * ⚠ The `Alert` type does not know about `renderRoot` (it is declared by `BoxProps`
 * of the polymorphic `Box`, not by the `Alert` factory), so the component is narrowed
 * by an alias - without `any`, which is forbidden by the linter in production code.
 */
type AlertRootProps = Parameters<typeof Alert>[0] & {
  readonly renderRoot?: (props: Record<string, unknown>) => ReactNode;
};

const AlertWithRoot = Alert as unknown as (props: AlertRootProps) => JSX.Element;

export function Banner({
  tone = 'info',
  title,
  text,
  icon,
  actions,
  dismiss,
  testId,
}: BannerProps): JSX.Element | null {
  const hasText = text !== undefined && text !== null && text !== '' && text !== false;
  const hasActions = actions !== undefined && actions.length > 0;

  /*
   * ⛔ `D15-06`: an element without data is not drawn. A strip without a heading, text and
   * actions is an empty colored ribbon that takes up space at the top of the screen and
   * reports exactly nothing; for a screen reader it is also a live region that
   * «announced» emptiness.
   */
  if (title === undefined && !hasText && !hasActions) return null;

  const body =
    hasText || hasActions ? (
      <>
        {hasText ? text : null}
        {hasActions ? (
          <Group gap="xs" mt="xs">
            {actions.map((action) => (
              <Button
                key={action.label}
                variant={action.variant ?? 'default'}
                onClick={action.onClick}
              >
                {action.label}
              </Button>
            ))}
          </Group>
        ) : null}
      </>
    ) : null;

  return (
    <AlertWithRoot
      variant="light"
      color={ToneColor[tone]}
      title={title}
      icon={icon}
      withCloseButton={dismiss !== undefined}
      /*
       * ⚠ Spreading, not `closeButtonLabel={dismiss?.label}`:
       * `exactOptionalPropertyTypes` (tsconfig) distinguishes «prop absent» from
       * «prop equals undefined», and Mantine declares these props without
       * `| undefined`.
       */
      {...(dismiss === undefined
        ? {}
        : { closeButtonLabel: dismiss.label, onClose: dismiss.onDismiss })}
      data-tone={tone}
      data-testid={testId}
      renderRoot={(rootProps: Record<string, unknown>) => (
        <div {...rootProps} role={ToneRole[tone]} />
      )}
    >
      {body}
    </AlertWithRoot>
  );
}

/**
 * Summary of an action just performed (`KIT.md` §6.4, rule `L7`).
 *
 * ⚠ This is the same `Banner` with the `success` tone - a separate name exists so that the
 * screen shows the INTENT («what happened and what next»), not just color. The tone
 * is fixed: a `ResultBanner` with the `danger` tone would simply be a
 * reading error.
 */
export function ResultBanner(props: Omit<BannerProps, 'tone'>): JSX.Element | null {
  return <Banner {...props} tone="success" />;
}
