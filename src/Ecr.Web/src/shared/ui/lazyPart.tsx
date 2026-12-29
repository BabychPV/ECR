import { Component, lazy, useEffect, useLayoutEffect, useRef, useState, type ComponentProps, type ComponentType, type ErrorInfo, type JSX, type LazyExoticComponent, type ReactNode } from 'react';
import { Alert, Button, Group, Portal, Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { useReturnFocusOnUnmount } from '@/shared/a11y/focusHooks';
import { pageReload } from './pageReload';
import { claimPartFailure } from './partFailures';
import { flushUnsaved, hasUnsavedChanges, unsavedCount } from './unsavedSources';

/** What stands in the place of a part that was not loaded. */
export interface NotLoadedProps<P> {
  readonly onRetry: () => void;
  /** «Try again» was pressed and did not help. */
  readonly again?: boolean;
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

interface DialogLike {
  readonly opened?: boolean;
  readonly onClose?: () => void;
  readonly onCancel?: () => void;
  readonly onOpenedChange?: (opened: boolean) => void;
}

/** How the part closes itself; `undefined` - it does not. */
function closeOf(part: object): (() => void) | undefined {
  const { onClose, onCancel, onOpenedChange } = part as DialogLike;
  const close = onClose ?? onCancel ?? (onOpenedChange === undefined ? undefined : () => onOpenedChange(false));

  return close === undefined ? undefined : () => close();
}

function PartNotLoaded({ onRetry, part }: NotLoadedProps<object>): JSX.Element | null {
  if ((part as DialogLike).opened === false) return null;
  const close = closeOf(part);

  return (
    <PartNotLoadedAlert text={t('common.partNotLoaded')} onRetry={onRetry}>
      {close !== undefined && <Button variant="default" onClick={close}>{t('common.close')}</Button>}
    </PartNotLoadedAlert>
  );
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

/**
 * For a button, a chip or a number in a line: no higher than what it stands for.
 *
 * ⛔ After a new version «Try again» never helps (the file is gone), so after a failed one the whole advice is on the screen, with the button for it.
 */
export function InlineNotLoaded({ onRetry, again = false }: { readonly onRetry: () => void; readonly again?: boolean }): JSX.Element {
  const button = useRef<HTMLButtonElement>(null);
  const [closed, setClosed] = useState(false);

  return (
    <>
      <Button ref={button} size="xs" variant="default" title={t('common.partNotLoaded')} onClick={onRetry} data-part-not-loaded="">
        {t('common.partNotLoadedShort')}
      </Button>
      {again && !closed && (
        <FloatingNotLoaded
          onRetry={onRetry}
          reload
          onClose={() => {
            setClosed(true);
            button.current?.focus();
          }}
        />
      )}
    </>
  );
}

/** Esc is for the message that has the focus: a dialog or a drawer under it (Mantine listens on the window) stays open. */
const OwnKeys = { 'data-mantine-stop-propagation': 'true' };

/** Reloads the page, first saving what can be saved; what was not saved is said, and only the next press reloads. */
function ReloadButton(): JSX.Element {
  const [saving, setSaving] = useState(false);
  const [left, setLeft] = useState<number | null>(null);
  const press = async (): Promise<void> => {
    if (left === null && hasUnsavedChanges()) {
      setSaving(true);
      const saved = await flushUnsaved().catch(() => false);
      setSaving(false);
      if (!saved) {
        setLeft(unsavedCount());
        return;
      }
    }
    pageReload.run();
  };

  return (
    <>
      <Button variant="default" loading={saving} onClick={() => void press()} {...OwnKeys}>{t('common.reloadPage')}</Button>
      {left !== null && <Text size="sm" fw={600} role="status">{t('unsaved.staleFailed', { count: left })}</Text>}
    </>
  );
}

/** For a dialog the person has asked for: over the page, as the dialog would be; it takes the focus and gives it back. */
export function FloatingNotLoaded({ onRetry, onClose, reload = false }: {
  readonly onRetry: () => void;
  readonly onClose?: (() => void) | undefined;
  readonly reload?: boolean;
}): JSX.Element {
  useReturnFocusOnUnmount();

  return (
    <Portal>
      <Alert
        color="statusWarning"
        data-part-not-loaded=""
        tabIndex={-1}
        {...OwnKeys}
        onKeyDown={(event) => {
          if (event.key !== 'Escape' || onClose === undefined) return;
          event.stopPropagation();
          onClose();
        }}
        style={{ position: 'fixed', insetInlineEnd: 16, bottom: 16, maxWidth: 420, zIndex: 300 }}
      >
        <Stack gap="xs">
          <Text size="sm">{t('common.partNotLoaded')}</Text>
          <Group gap="sm">
            <Button variant="default" autoFocus onClick={onRetry} {...OwnKeys}>{t('common.partTryAgain')}</Button>
            {reload && <ReloadButton />}
            {onClose !== undefined && <Button variant="default" onClick={onClose} {...OwnKeys}>{t('common.close')}</Button>}
          </Group>
        </Stack>
      </Alert>
    </Portal>
  );
}

/** A dialog that is closed says nothing; an open one is closed the way it closes itself. */
export function DialogNotLoaded({ onRetry, again = false, part }: NotLoadedProps<object>): JSX.Element | null {
  if ((part as DialogLike).opened === false) return null;

  return <FloatingNotLoaded onRetry={onRetry} reload={again} onClose={closeOf(part)} />;
}

/** `DialogNotLoaded` for a dialog that is not opened by `opened`, but by what it is about. */
export function dialogNotLoaded<P extends object>(isOpen: (part: P) => boolean): (props: NotLoadedProps<P>) => JSX.Element | null {
  return function DialogOfNotLoaded(props: NotLoadedProps<P>): JSX.Element | null {
    return isOpen(props.part) ? <DialogNotLoaded {...props} /> : null;
  };
}

const Focusable = 'input:not([disabled]):not([type="hidden"]), select:not([disabled]), textarea:not([disabled]), button:not([disabled]), a[href], [tabindex]';

/**
 * What came after «Try again». The button that had the focus is gone with its message, so the focus is given to the first field of the part, or to
 * the button of the message, if it was not loaded again. ⚠ A dialog takes the focus itself; a person who is already elsewhere is left alone.
 */
function AfterRetry({ children }: { readonly children: ReactNode }): JSX.Element {
  const box = useRef<HTMLSpanElement>(null);
  useEffect(() => {
    if (document.activeElement !== null && document.activeElement !== document.body) return;
    box.current?.querySelector<HTMLElement>(Focusable)?.focus();
  }, []);

  return <span ref={box} style={{ display: 'contents' }}>{children}</span>;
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
        claimPartFailure(error);
        throw error;
      }),
    );
  let next = attempt();

  return class LazyPart extends Component<ComponentProps<T>, { readonly Part: LazyExoticComponent<T>; readonly thrown: { readonly error: unknown } | null; readonly retries: number }> {
    override state = { Part: next, thrown: null as { readonly error: unknown } | null, retries: 0 };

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
      this.setState(({ retries }) => ({ Part: next, thrown: null, retries: retries + 1 }));
    };

    override render(): ReactNode {
      const { thrown, retries } = this.state;
      // `ComponentProps<T>` of an open `T` is not reduced by the compiler, so the types are said here.
      const props = this.props as ComponentProps<T>;
      const Part = this.state.Part as ComponentType<ComponentProps<T>>;
      if (thrown !== null && !failures.has(thrown.error)) throw thrown.error;
      const shown = thrown === null ? <Part {...props} /> : <NotLoaded onRetry={this.retry} again={retries > 0} part={props} />;

      return retries === 0 ? shown : <AfterRetry key={`${String(retries)}${thrown === null ? '' : ' failed'}`}>{shown}</AfterRetry>;
    }
  };
}
