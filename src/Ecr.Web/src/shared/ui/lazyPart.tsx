import { Component, lazy, useLayoutEffect, useRef, type ComponentProps, type ComponentType, type ErrorInfo, type JSX, type LazyExoticComponent, type ReactNode } from 'react';
import { Alert, Button, Group, Portal, Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { useReturnFocusOnUnmount } from '@/shared/a11y/focusHooks';

/** What stands in the place of a part that was not loaded. */
export interface NotLoadedProps<P> {
  readonly onRetry: () => void;
  /** The props the part would have got. */
  readonly part: P;
}

/** The message in the place of the part: it comes to the person, who may have pressed a button far from it. */
export function PartNotLoadedAlert({ title, text, onRetry, children }: {
  readonly title?: string;
  readonly text: string;
  readonly onRetry: () => void;
  readonly children?: ReactNode;
}): JSX.Element {
  const box = useRef<HTMLDivElement>(null);
  useLayoutEffect(() => {
    // ⛔ In braces: a new Chromium returns a promise here, and React would call it as the clean-up of the effect.
    box.current?.scrollIntoView({ block: 'nearest' });
  }, []);

  return (
    <Alert ref={box} color="statusWarning" title={title} data-part-not-loaded="">
      <Stack gap="xs">
        <Text size="sm">{text}</Text>
        <Group gap="sm">
          <Button variant="default" onClick={onRetry}>{t('common.partTryAgain')}</Button>
          {children}
        </Group>
      </Stack>
    </Alert>
  );
}

function PartNotLoaded({ onRetry }: { readonly onRetry: () => void }): JSX.Element {
  return <PartNotLoadedAlert text={t('common.partNotLoaded')} onRetry={onRetry} />;
}

/** For a panel or a notice beside a living table, which may fail with nobody asking for it: it stands in its place and moves nothing on the screen. */
export function PanelNotLoaded({ onRetry }: { readonly onRetry: () => void }): JSX.Element {
  return (
    <Alert color="statusWarning" data-part-not-loaded="">
      <Group gap="sm">
        <Text size="sm">{t('common.partNotLoaded')}</Text>
        <Button variant="default" onClick={onRetry}>{t('common.partTryAgain')}</Button>
      </Group>
    </Alert>
  );
}

/** For a button, a chip or a number in a line: no higher than what it stands for. */
export function InlineNotLoaded({ onRetry }: { readonly onRetry: () => void }): JSX.Element {
  return (
    <Button size="compact-xs" variant="default" title={t('common.partNotLoaded')} onClick={onRetry} data-part-not-loaded="">
      {t('common.partNotLoadedShort')}
    </Button>
  );
}

/** For a dialog the person has asked for: over the page, as the dialog would be; it takes the focus and gives it back. */
export function FloatingNotLoaded({ onRetry, onClose }: { readonly onRetry: () => void; readonly onClose?: (() => void) | undefined }): JSX.Element {
  useReturnFocusOnUnmount();

  return (
    <Portal>
      <Alert color="statusWarning" data-part-not-loaded="" style={{ position: 'fixed', insetInlineEnd: 16, bottom: 16, maxWidth: 420, zIndex: 300 }}>
        <Stack gap="xs">
          <Text size="sm">{t('common.partNotLoaded')}</Text>
          <Group gap="sm">
            <Button variant="default" autoFocus onClick={onRetry}>{t('common.partTryAgain')}</Button>
            {onClose !== undefined && <Button variant="default" onClick={onClose}>{t('common.close')}</Button>}
          </Group>
        </Stack>
      </Alert>
    </Portal>
  );
}

interface DialogLike {
  readonly opened?: boolean;
  readonly onClose?: () => void;
  readonly onCancel?: () => void;
  readonly onOpenedChange?: (opened: boolean) => void;
}

/** A dialog that is closed says nothing; an open one is closed the way it closes itself. */
export function DialogNotLoaded({ onRetry, part }: NotLoadedProps<object>): JSX.Element | null {
  const { opened, onClose, onCancel, onOpenedChange } = part as DialogLike;
  if (opened === false) return null;
  const close = onClose ?? onCancel ?? (onOpenedChange === undefined ? undefined : () => onOpenedChange(false));

  return <FloatingNotLoaded onRetry={onRetry} onClose={close === undefined ? undefined : () => close()} />;
}

/**
 * `React.lazy` for a part INSIDE a form: a part that was not loaded says so in its own place and can be loaded again.
 *
 * ⛔ With a bare `lazy()` the failure goes up to the boundary of the route, the page is replaced by the error screen, and everything typed on it is
 * lost. An error of the part itself, not of its loading, still goes there.
 *
 * ⚠ While it loads, the caller's `Suspense` shows its fallback, as with `lazy()`.
 *
 * @param NotLoaded What to show instead, if the common message is not enough.
 */
// ⚠ The signature of `React.lazy`: with anything narrower the props of the part are not inferred.
// eslint-disable-next-line @typescript-eslint/no-explicit-any
export function lazyPart<T extends ComponentType<any>>(
  load: () => Promise<{ default: T }>,
  NotLoaded: ComponentType<NotLoadedProps<ComponentProps<T>>> = PartNotLoaded,
): ComponentType<ComponentProps<T>> {
  const failures = new Set<unknown>();
  // `lazy()` keeps a failure for good: every new attempt needs a new one.
  const attempt = (): LazyExoticComponent<T> =>
    lazy(() =>
      load().catch((error: unknown) => {
        failures.add(error);
        throw error;
      }),
    );
  let next = attempt();

  return class LazyPart extends Component<ComponentProps<T>, { readonly Part: LazyExoticComponent<T>; readonly thrown: { readonly error: unknown } | null }> {
    override state = { Part: next, thrown: null as { readonly error: unknown } | null };

    static getDerivedStateFromError(error: unknown): { thrown: { error: unknown } } {
      return { thrown: { error } };
    }

    override componentDidCatch(error: unknown, info: ErrorInfo): void {
      if (!failures.has(error)) return;
      console.error('A part of the form was not loaded.', error, info.componentStack);
      // The part opened anew (a dialog) does not start with the old failure.
      if (next === this.state.Part) next = attempt();
    }

    readonly retry = (): void => {
      if (next === this.state.Part) next = attempt();
      this.setState({ Part: next, thrown: null });
    };

    override render(): ReactNode {
      const { thrown } = this.state;
      // `ComponentProps<T>` of an open `T` is not reduced by the compiler, so the types are said here.
      const props = this.props as ComponentProps<T>;
      const Part = this.state.Part as ComponentType<ComponentProps<T>>;
      if (thrown === null) return <Part {...props} />;
      if (!failures.has(thrown.error)) throw thrown.error;

      return <NotLoaded onRetry={this.retry} part={props} />;
    }
  };
}
