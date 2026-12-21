import {
  useCallback,
  useEffect,
  useRef,
  useState,
  type CSSProperties,
  type JSX,
  type KeyboardEvent,
  type PointerEvent,
} from 'react';
import { CloseButton, Group, Modal, useProps, type ModalProps, type ModalRootProps } from '@mantine/core';
import { hasText, t } from '@/shared/i18n';
import {
  NormalSize,
  dragResize,
  keyResize,
  readSize,
  writeSize,
  type Box,
  type ModalSize,
} from './modalSize';
import { ResizableModalContext } from './resizableModalContext';
// ⚠ Via `FormModal`, not directly from `dialogEnter`/`dialogGuard`: this way the shell is ONE shared chunk, not three
// (each chunk is an index in the entry point's dependency map for every route; budget D-132).
import { submitOnEnter, useDialogGuard } from './FormModal';
// Window styles — in `FormModal.css` (shared dialog shell file).
import './FormModal.css';

/**
 * A dialog that can be expanded to full screen or dragged by a corner (P44, human request 24.10:
 * «all popup windows related to formulas and methodologies must be
 * resizable»).
 *
 * The same props as Mantine's `Modal`, plus `sizeKey` — the window kind under which the
 * last size is remembered (`methodology.formula`, `template.formula`…):
 * - a button in the header (and double click on the header) — full screen ↔ normal size;
 *   returning to normal erases the remembered one;
 * - a handle in the bottom right corner — drag with mouse/finger or arrows (`Shift` — larger step);
 *   on a narrow screen there is no handle (CSS), the button remains;
 * - content fills the height, long content scrolls inside the body, the expression editor grows with the window
 *   (`resizableModalContext.ts`, `ExpressionEditor`).
 *
 * ⛔ Composed from parts (`Modal.Root`/`Content`/`Header`…), not wrapped in `Modal`: the button must
 * sit NEXT to the close cross, not in the title. Inside `<h2>` its name would end up in the dialog's accessible
 * name (`aria-labelledby` → title), and «Formula» would become «Formula Full screen» — for
 * the screen reader and for every `getByRole('dialog', { name })` in tests.
 *
 * ⚠ Theme defaults for `Modal` (`theme.ts`: transition duration, the cross's `aria-label`) the parts
 * do not pick up themselves — `useProps('Modal', …)` pulls them in the same way `Modal` does.
 *
 * ⚠ There is deliberately no size animation: switching is instant, so `prefers-reduced-motion` disables nothing
 * here; the opening transition is the same as the theme's.
 */
export type ResizableModalProps = Omit<ModalProps, 'classNames' | 'stackId' | '__staticSelector'> & {
  /** Window kind for remembering size (`localStorage`, `ecr.modalSize.<sizeKey>`). */
  readonly sizeKey: string;

  /**
   * ✎ G1 (tester 06.12): `Esc`/backdrop/cross with UNSAVED input ask «Discard changes?» (`dialogGuard.tsx`).
   * `dirty` is the owner's exact signal; without it — «there was input into fields after opening». The guard is enabled by `guard`.
   */
  readonly dirty?: boolean | undefined;
  readonly guard?: boolean | undefined;
};

const ModalDefaults: Partial<ModalProps> = { withOverlay: true, withCloseButton: true };

/** Name of the «full screen» button — constant: the state is carried by `aria-pressed`, not by a changing name. */
function fullScreenLabel(): string {
  return hasText('common.modal.fullScreen') ? t('common.modal.fullScreen') : 'Full screen';
}

/** Button hint: what will happen on press. */
function toggleHint(full: boolean): string {
  if (full) return hasText('common.modal.restore') ? t('common.modal.restore') : 'Restore size';
  return hasText('common.modal.expand') ? t('common.modal.expand') : 'Expand';
}

function resizeLabel(): string {
  return hasText('common.modal.resize') ? t('common.modal.resize') : 'Resize window';
}

function resizeHint(): string {
  return hasText('common.modal.resizeHint')
    ? t('common.modal.resizeHint')
    : 'Drag the corner or use the arrow keys; Shift makes bigger steps.';
}

function viewport(): Box {
  return { width: globalThis.innerWidth, height: globalThis.innerHeight };
}

/** Four arrows outward — expand; inward — collapse. */
function ToggleGlyph({ full }: { readonly full: boolean }): JSX.Element {
  return (
    <svg
      width={16}
      height={16}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={2}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <path
        d={
          full
            ? 'M9 4v5H4M15 4v5h5M9 20v-5H4M15 20v-5h5'
            : 'M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5'
        }
      />
    </svg>
  );
}

export function ResizableModal(props: ResizableModalProps): JSX.Element {
  // ✎ Review b3716df70: the guard is OPT-IN (`guard`): a view, simulation or search window has no input, and the question
  // «Discard?» on changing the simulation period would be wrong. Editors (formula, rule, conditional formatting) enable it.
  const { sizeKey, dirty, guard = false, ...rest } = props;
  const {
    title,
    withOverlay,
    overlayProps,
    withCloseButton,
    closeButtonProps,
    children,
    size: defaultSize,
    fullScreen: forcedFullScreen,
    centered,
    opened,
    onClose,
    ...others
  } = useProps('Modal', ModalDefaults, rest);

  // ⚠ `useProps` returns every optional prop as `T | undefined`, and `exactOptionalPropertyTypes`
  // does not allow `undefined` where a prop is merely optional; the values are the same as `Modal` would get.
  const root = others as Partial<ModalRootProps>;
  const shell = useDialogGuard({ opened, onClose, guard, dirty });

  const [size, setSize] = useState<ModalSize>(() => readSize(sizeKey));
  const content = useRef<HTMLDivElement | null>(null);
  const drag = useRef<{ readonly x: number; readonly y: number; readonly start: Box } | null>(null);

  // ⚠ Re-read on EVERY open: the same window (same `sizeKey`) lives on several
  // screens, and a size changed on one must apply on the other too.
  useEffect(() => {
    if (opened) setSize(readSize(sizeKey));
  }, [opened, sizeKey]);

  const commit = useCallback(
    (next: ModalSize) => {
      setSize(next);
      writeSize(sizeKey, next);
    },
    [sizeKey],
  );

  const full = forcedFullScreen === true || size.mode === 'full';

  // ⛔ Initial focus — where it was before P44 (`data-autofocus` or the cross). Mantine's focus trap
  // takes the FIRST tabbable node, and the «Full screen» button sits in the DOM before the cross (just
  // as on screen — Tab order matches the visible one). So until the first focus inside the window
  // the button is out of Tab order (`tabIndex=-1`) and returns to it on the first key or press
  // inside the window. Without a trap (`trapFocus={false}`) there is no initial focus — it is tabbable at once.
  //
  // ⚠ NOT «on first focus»: Mantine's trap sets initial focus TWICE (`useFocusTrap`: both in
  // `setRef` and in an effect, both via `setTimeout`), and the second call would already find the button.
  // ⚠ `tabIndex` is also changed directly in the DOM, synchronously: the trap's Tab handler (`scopeTab`, on
  // `document`) and the browser itself read the order in THIS very keypress, before React re-renders.
  const trapsFocus = root.trapFocus !== false;
  const [armed, setArmed] = useState(false);
  const toggleButton = useRef<HTMLButtonElement | null>(null);
  const arm = (): void => {
    if (armed) return;
    if (toggleButton.current !== null) toggleButton.current.tabIndex = 0;
    setArmed(true);
  };
  useEffect(() => {
    if (!opened) setArmed(false);
  }, [opened]);

  const toggle = useCallback(() => {
    commit(size.mode === 'full' ? NormalSize : { mode: 'full' });
  }, [commit, size.mode]);

  /** Current window size on screen — the starting point when it has not been dragged yet. */
  const measured = (): Box => {
    if (size.mode === 'custom') return { width: size.width, height: size.height };
    const rect = content.current?.getBoundingClientRect();
    return { width: rect?.width ?? 0, height: rect?.height ?? 0 };
  };

  const onPointerDown = (event: PointerEvent<HTMLButtonElement>): void => {
    if (event.button !== 0) return;
    event.preventDefault();
    // ⚠ Capture — so that movement outside the handle (cursor faster than the re-render) is not lost; without
    // support (old engine, jsdom) dragging works the same, only with the cursor over the handle.
    try {
      event.currentTarget.setPointerCapture(event.pointerId);
    } catch {
      // See above.
    }
    drag.current = { x: event.clientX, y: event.clientY, start: measured() };
  };

  const onPointerMove = (event: PointerEvent<HTMLButtonElement>): void => {
    const from = drag.current;
    if (from === null) return;

    const box = dragResize(from.start, event.clientX - from.x, event.clientY - from.y, centered === true, viewport());
    setSize({ mode: 'custom', ...box });
  };

  const onPointerEnd = (event: PointerEvent<HTMLButtonElement>): void => {
    if (drag.current === null) return;
    drag.current = null;
    try {
      event.currentTarget.releasePointerCapture(event.pointerId);
    } catch {
      // There was no capture — nothing to release.
    }
    // Write — once per release, not on every mouse move.
    if (size.mode === 'custom') writeSize(sizeKey, size);
  };

  const onKeyDown = (event: KeyboardEvent<HTMLButtonElement>): void => {
    const box = keyResize(measured(), event.key, event.shiftKey, viewport());
    if (box === null) return;

    // ⚠ Arrows only: `Escape`, `Tab` pass through — to closing the window and the focus trap.
    event.preventDefault();
    commit({ mode: 'custom', ...box });
  };

  const custom = !full && size.mode === 'custom';
  // ⚠ Width — directly on the content (`flex-basis`), not via the `size` prop: Mantine converts pixels to
  // `rem × --mantine-scale`, and the theme scales the scale, so 636px via the prop became ~574px and the corner
  // lagged behind the cursor. Mantine's `max-width`/`max-height` keep the window on screen anyway.
  const contentStyle: CSSProperties | undefined = custom
    ? { flex: `0 0 ${String(size.width)}px`, height: `${String(size.height)}px` }
    : undefined;

  return (
    <ResizableModalContext.Provider value>
      <Modal.Root
        {...root}
        opened={opened}
        onClose={shell.requestClose}
        centered={centered === true}
        fullScreen={full}
        {...(defaultSize === undefined ? {} : { size: defaultSize })}
        classNames={{ content: 'ecr-rm-content', body: 'ecr-rm-body', header: 'ecr-rm-header' }}
      >
        {withOverlay === true && <Modal.Overlay {...overlayProps} />}
        <Modal.Content
          ref={content}
          style={contentStyle}
          data-rm-size={full ? 'full' : size.mode}
          data-rm-width={custom ? size.width : undefined}
          data-rm-height={custom ? size.height : undefined}
          onKeyDownCapture={arm}
          onPointerDownCapture={arm}
        >
          <Modal.Header>
            {title !== undefined && title !== null && title !== false && (
              <Modal.Title onDoubleClick={toggle}>{title}</Modal.Title>
            )}
            <Group gap="xs" wrap="nowrap" className="ecr-rm-actions">
              {/*
                ⚠ `CloseButton` with its own icon, not `ActionIcon`: the same look and size as
                the cross next to it, and without a separate `ActionIcon` chunk (+1.2 KB gzip per route, D-132).
              */}
              <CloseButton
                icon={<ToggleGlyph full={full} />}
                aria-label={fullScreenLabel()}
                aria-pressed={full}
                title={toggleHint(full)}
                onClick={toggle}
                disabled={forcedFullScreen === true}
                ref={toggleButton}
                tabIndex={armed || !trapsFocus ? 0 : -1}
                data-rm-toggle
              />
              {withCloseButton === true && <Modal.CloseButton {...closeButtonProps} />}
            </Group>
          </Modal.Header>
          <Modal.Body>
            <div
              className="ecr-rm-fill"
              onKeyDown={submitOnEnter}
              onInputCapture={shell.onInputCapture}
              onChangeCapture={shell.onChangeCapture}
              onClickCapture={shell.onClickCapture}
              onKeyDownCapture={shell.onKeyDownCapture}
            >
              {children}
            </div>
            {shell.prompt}
          </Modal.Body>
          {!full && (
            <button
              type="button"
              className="ecr-rm-handle"
              aria-label={resizeLabel()}
              title={resizeHint()}
              aria-keyshortcuts="ArrowUp ArrowDown ArrowLeft ArrowRight"
              onPointerDown={onPointerDown}
              onPointerMove={onPointerMove}
              onPointerUp={onPointerEnd}
              onPointerCancel={onPointerEnd}
              onKeyDown={onKeyDown}
              data-rm-handle
            />
          )}
        </Modal.Content>
      </Modal.Root>
    </ResizableModalContext.Provider>
  );
}
