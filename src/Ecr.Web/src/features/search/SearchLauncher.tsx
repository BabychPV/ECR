import { Suspense, useCallback, useEffect, useRef, useState, type JSX } from 'react';
import { Button, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';
import type { PaletteScreenGroup } from './commandItems';
import { belongsToSomeoneElse, isPaletteHotkey } from './paletteHotkey';
import { claimPartFailure } from '@/shared/ui/partFailures';

/**
 * Entry to the command palette from the shell: a header button and `Ctrl+K`/`⌘K`.
 *
 * ⛔ The palette itself — ONLY by dynamic `import()`. The shell lands in every
 * route of the `D-132` budget, so only this file stays in the static bundle:
 * the button and the key listener. A static import of `DataSearchPalette` here is a defect,
 * and it is caught by `__tests__/SearchLauncher.lazy.test.tsx` («модуль палітри не
 * обчислено до першого відкриття»).
 */
const loadPalette = () => import('./DataSearchPalette');

const DataSearchPalette = lazyPart(async () => ({
  default: (await loadPalette()).DataSearchPalette,
}), DialogNotLoaded);

/** Chunk warm-up on intent (hover/focus on the button); a failure is no reason to crash. */
function prefetchPalette(): void {
  loadPalette().catch(claimPartFailure);
}

/** Stable empty list: a new `[]` on every render would reset the palette memo. */
const NoGroups: readonly PaletteScreenGroup[] = [];

const isApple =
  typeof navigator !== 'undefined' && /Mac|iPhone|iPad/i.test(navigator.userAgent);

/**
 * Search button in the header and the palette hotkey.
 *
 * `groups` — menu groups with items permitted to the user (UI-12): the palette
 * offers exactly the screens the menu does (UI-30).
 */
export function SearchLauncher({ groups = NoGroups }: { groups?: readonly PaletteScreenGroup[] } = {}): JSX.Element {
  const [opened, setOpened] = useState(false);
  // The palette is mounted on first open and then stays (closing animation).
  const [requested, setRequested] = useState(false);
  const returnTo = useRef<HTMLElement | null>(null);
  // ✎ DOCUX (UI review 27.11): text typed right after Ctrl+K while the lazy palette chunk is loading and the field is not yet focused.
  const typed = useRef('');
  const takeTyped = useCallback((): string => {
    const text = typed.current;
    typed.current = '';
    return text;
  }, []);

  const open = useCallback((): void => {
    const current = document.activeElement;
    returnTo.current =
      current instanceof HTMLElement && current !== document.body ? current : null;
    typed.current = '';
    setRequested(true);
    setOpened(true);
  }, []);

  const finish = useCallback((restoreFocus: boolean): void => {
    setOpened(false);
    const target = returnTo.current;
    returnTo.current = null;

    // ⚠ After the dialog releases the focus trap — hence on the next tick.
    if (restoreFocus && target !== null) {
      setTimeout(() => {
        if (target.isConnected) target.focus();
      }, 0);
    }
  }, []);

  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent): void => {
      if (!isPaletteHotkey(event) || belongsToSomeoneElse(event)) return;

      // ⚠ Otherwise the browser would take `Ctrl+K` for itself (search in the address bar).
      event.preventDefault();
      open();
    };

    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [open]);

  // ✎ DOCUX: while the palette is opening and its field is not yet focused, characters must not go to the grid or be lost — they
  // accumulate here and are appended to the field as soon as it gets focus (`takeTyped`).
  useEffect(() => {
    if (!opened) return undefined;
    const onKey = (event: KeyboardEvent): void => {
      if (event.ctrlKey || event.metaKey || event.altKey || event.isComposing) return;
      const target = event.target instanceof Element ? event.target : null;
      if (target?.closest('[data-palette-input]') != null) return;
      if (event.key.length === 1) typed.current += event.key;
      else if (event.key === 'Backspace') typed.current = typed.current.slice(0, -1);
      else return;
      event.preventDefault();
      event.stopPropagation();
    };
    window.addEventListener('keydown', onKey, true);
    return () => window.removeEventListener('keydown', onKey, true);
  }, [opened]);

  const label = t('search.open');

  return (
    <>
      <Button
        variant="default"
        aria-label={label}
        aria-haspopup="dialog"
        aria-keyshortcuts="Control+K Meta+K"
        onClick={open}
        onMouseEnter={prefetchPalette}
        onFocus={prefetchPalette}
        leftSection={<SearchIcon />}
        rightSection={
          // ⚠ Not `Kbd`: this is one more component in the static bundle of every route.
          <Text span size="xs" ff="monospace" visibleFrom="sm" aria-hidden="true">
            {isApple ? '⌘K' : 'Ctrl K'}
          </Text>
        }
      >
        <Text span size="xs" visibleFrom="sm">
          {label}
        </Text>
      </Button>

      {requested && (
        <Suspense fallback={null}>
          <DataSearchPalette
            opened={opened}
            onClose={() => finish(true)}
            onPicked={() => finish(false)}
            groups={groups}
            takeTyped={takeTyped}
          />
        </Suspense>
      )}
    </>
  );
}

/** Magnifier — the same line style as in `shared/ui/navIcons.tsx`. */
function SearchIcon(): JSX.Element {
  return (
    <svg
      width={16}
      height={16}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.75}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <circle cx="11" cy="11" r="7" />
      <path d="m20 20-3.5-3.5" />
    </svg>
  );
}
