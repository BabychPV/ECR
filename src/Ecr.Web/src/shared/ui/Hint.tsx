import {
  cloneElement,
  useEffect,
  useId,
  useState,
  type FocusEvent,
  type JSX,
  type KeyboardEvent,
  type MouseEvent,
  type ReactElement,
} from 'react';
import { Popover, type FloatingPosition } from '@mantine/core';

/** Trigger props that `Hint` supplements without overwriting its own. */
interface TriggerProps {
  readonly 'aria-describedby'?: string | undefined;
  readonly 'aria-label'?: string | undefined;
  readonly tabIndex?: number | undefined;
  readonly onFocus?: ((event: FocusEvent<HTMLElement>) => void) | undefined;
  readonly onBlur?: ((event: FocusEvent<HTMLElement>) => void) | undefined;
  readonly onMouseEnter?: ((event: MouseEvent<HTMLElement>) => void) | undefined;
  readonly onMouseLeave?: ((event: MouseEvent<HTMLElement>) => void) | undefined;
  readonly onKeyDown?: ((event: KeyboardEvent<HTMLElement>) => void) | undefined;
}

interface HintProps {
  /** The hint text - already translated (`t(...)`). */
  readonly label: string;

  /**
   * Trigger: one element that accepts a `ref` (Mantine components, `<a>`,
   * `<span>`…). Its own handlers and `aria-describedby` are preserved.
   */
  readonly children: ReactElement<TriggerProps>;

  /**
   * `true` - the trigger is not focusable by itself (badge, text, `<code>`), and
   * `Hint` gives it `tabIndex=0`. Not needed for links and buttons: they are already
   * in the tab order, and an extra stop would only double it.
   */
  readonly focusable?: boolean | undefined;

  /** The side from which the hint appears; by default - above the trigger. */
  readonly position?: FloatingPosition | undefined;

  /**
   * `true` - the hint is not shown and does not describe the trigger, but the MARKUP is
   * the same. For a trigger that needs the hint in only one state (a menu
   * item without text): a conditional wrapper would remount it on every
   * toggle, and keyboard focus would fall to `body` (WCAG 2.4.3).
   */
  readonly disabled?: boolean | undefined;
}

/**
 * An explanatory hint, available from the keyboard and to a screen reader.
 *
 * ⛔ A replacement for the `title` attribute, not decoration. The browser shows `title` only under
 * the mouse: it is never visible from the keyboard, nor on a touch screen, and
 * screen readers read it inconsistently. Here there are three channels instead of one:
 *
 * 1. **Description** - `aria-describedby` on the trigger points to a hidden node with
 *    the same text. The node is in the DOM ALWAYS, not only when the hint is
 *    open: the reader announces the description together with the name on focus, without hover.
 *    `hidden` does not interfere - a node that is explicitly referenced is included in the description
 *    (accname 1.2, step 2A), and is not read a second time on its own.
 * 2. **A visible hint** opens on both hover and FOCUS.
 * 3. **Escape** closes it without moving either the focus or the mouse (WCAG 1.4.13).
 *
 * ⛔ `Popover`, not Mantine `Tooltip` - because of the route budget (`D-132`).
 * `Tooltip` pulls in its own `@floating-ui/react` interactions (`useHover`,
 * `useFocus`, `useRole`, `useDelayGroup`…), which are nowhere else on the page
 * of snapshots, and `SnapshotsPage` crossed the limit: 250.1 KB gzip against 250.
 * `Popover` is already in the graph of every screen with a `Select` (via `Combobox`), so
 * the cost is 0.7 KB, not 3.5. The `tooltip` role is set explicitly, the `Popover` roles
 * (`dialog`, `aria-haspopup`, `aria-expanded`) are disabled with `withRoles={false}`:
 * this is a hint, not a dialog, and focus does not move into it.
 *
 * ⚠ The open state is our own, not Mantine's built-in events: the built-in `Tooltip` focus
 * (`useFocus`, `visibleOnly`) depends on `:focus-visible`, and
 * a controlled `Popover` does not open by itself at all.
 *
 * ⚠ Hovering the hint itself keeps it open (WCAG 1.4.13, «hoverable»):
 * otherwise text wider than the screen could not be finished reading by zooming it.
 *
 * ⚠ Colors come from the theme: the Mantine `Popover` background (`white` / `dark.6`), the text -
 * `--mantine-color-text`, i.e. `surfaces.*.text` (`cssVariables.ts`).
 * The contrast of both pairs is measured by `Hint.test.tsx` on the app's MERGED theme.
 */
export function Hint({
  label,
  children,
  focusable = false,
  position = 'top',
  disabled = false,
}: HintProps): JSX.Element {
  const id = `${useId()}-hint`;
  const [hovered, setHovered] = useState(false);
  const [focused, setFocused] = useState(false);
  const [overTip, setOverTip] = useState(false);
  const [dismissed, setDismissed] = useState(false);

  const opened = (hovered || focused || overTip) && !dismissed && !disabled;

  // Escape also when focus is not on the trigger (the hint was opened by the mouse).
  useEffect(() => {
    if (!opened) return undefined;

    const onKey = (event: globalThis.KeyboardEvent): void => {
      if (event.key === 'Escape') setDismissed(true);
    };

    document.addEventListener('keydown', onKey);

    return () => document.removeEventListener('keydown', onKey);
  }, [opened]);

  const own = children.props;
  // ⚠ A description that literally repeats the trigger's name (`aria-label`) would be announced
  // by the reader twice: «Documents, link, Documents».
  const describes = !disabled && own['aria-label'] !== label;
  const describedBy = [own['aria-describedby'], describes ? id : undefined].filter(Boolean).join(' ');

  const trigger = cloneElement(children, {
    'aria-describedby': describedBy.length > 0 ? describedBy : undefined,
    ...(focusable ? { tabIndex: own.tabIndex ?? 0 } : {}),
    onFocus: (event: FocusEvent<HTMLElement>) => {
      own.onFocus?.(event);
      setFocused(true);
    },
    onBlur: (event: FocusEvent<HTMLElement>) => {
      own.onBlur?.(event);
      setFocused(false);
      if (!hovered && !overTip) setDismissed(false);
    },
    onMouseEnter: (event: MouseEvent<HTMLElement>) => {
      own.onMouseEnter?.(event);
      setHovered(true);
    },
    onMouseLeave: (event: MouseEvent<HTMLElement>) => {
      own.onMouseLeave?.(event);
      setHovered(false);
      if (!focused && !overTip) setDismissed(false);
    },
    onKeyDown: (event: KeyboardEvent<HTMLElement>) => {
      own.onKeyDown?.(event);
      // ⚠ Only when the hint is open: otherwise Escape belongs to whatever is
      // around (a modal window, a menu), and it must not be intercepted.
      if (event.key === 'Escape' && opened) {
        event.stopPropagation();
        setDismissed(true);
      }
    },
  });

  return (
    <>
      <Popover
        opened={opened}
        // ⛔ Without `onClose`: `Popover` calls it on EVERY transition of
        // `opened` to `false` (`use-popover`, `useDidUpdate`), not only on
        // Escape/an outside click - and a plain mouse move-away would leave the
        // hint «dismissed» forever. `Hint` handles Escape itself.
        withRoles={false}
        returnFocus={false}
        trapFocus={false}
        position={position}
        withArrow
        shadow="md"
      >
        <Popover.Target>{trigger}</Popover.Target>
        <Popover.Dropdown
          role="tooltip"
          maw={280}
          p="xs"
          fz="sm"
          data-hint-tooltip=""
          onMouseEnter={() => setOverTip(true)}
          onMouseLeave={() => {
            setOverTip(false);
            if (!focused && !hovered) setDismissed(false);
          }}
        >
          {label}
        </Popover.Dropdown>
      </Popover>
      {describes && (
        <span id={id} hidden data-hint-text="">
          {label}
        </span>
      )}
    </>
  );
}
