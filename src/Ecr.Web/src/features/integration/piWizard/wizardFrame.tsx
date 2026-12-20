import { useCallback, useState, type CSSProperties, type JSX, type PointerEvent as ReactPointerEvent } from 'react';
import { ActionIcon } from '@mantine/core';
import { t } from '@/shared/i18n';
import { Hint } from '@/shared/ui/Hint';

/**
 * The "Add PI data" wizard frame: stretchable by an edge/corner and expandable to almost the whole screen (12.12, human:
 * "make it possible to stretch the window"). The size lives in the tab's `sessionStorage` — reopening keeps it.
 */

const StorageKey = 'ecr.piWizard.frame';
export const MinWidth = 720;
export const MinHeight = 480;
/** Window margins from the screen edges when expanded (≥ 90 % of the screen). */
const MaxWidthCss = '98vw';
const MaxHeightCss = '96dvh';
/** Default width — as it was before stretching. */
const DefaultWidthCss = 'min(1280px, 96vw)';

interface Frame {
  readonly width: number | null;
  readonly height: number | null;
  readonly maximized: boolean;
}

const DefaultFrame: Frame = { width: null, height: null, maximized: false };

function load(): Frame {
  try {
    const raw = globalThis.sessionStorage.getItem(StorageKey);
    if (raw === null) {
      return DefaultFrame;
    }
    const v = JSON.parse(raw) as Partial<Frame>;
    const num = (x: unknown): number | null => (typeof x === 'number' && Number.isFinite(x) ? x : null);
    return { width: num(v.width), height: num(v.height), maximized: v.maximized === true };
  } catch {
    return DefaultFrame;
  }
}

function save(frame: Frame): void {
  try {
    globalThis.sessionStorage.setItem(StorageKey, JSON.stringify(frame));
  } catch {
    // storage unavailable — the size is simply not saved
  }
}

export interface WizardFrame {
  readonly maximized: boolean;
  /** `Modal.Content` styles: size, flex column and the height of the step 1 pane (variable `--pi-wizard-pane-h`). */
  readonly contentStyle: CSSProperties;
  readonly toggleMaximized: () => void;
  readonly startResize: (edge: ResizeEdge, e: ReactPointerEvent<HTMLElement>) => void;
}

export type ResizeEdge = 'e' | 's' | 'se';

export function useWizardFrame(): WizardFrame {
  const [frame, setFrame] = useState<Frame>(load);

  const update = useCallback((next: Frame) => {
    setFrame(next);
    save(next);
  }, []);

  const toggleMaximized = useCallback(() => {
    update({ ...frame, maximized: !frame.maximized });
  }, [frame, update]);

  const startResize = useCallback(
    (edge: ResizeEdge, e: ReactPointerEvent<HTMLElement>) => {
      const content = e.currentTarget.parentElement;
      if (content === null || e.button !== 0) {
        return;
      }
      e.preventDefault();
      const handle = e.currentTarget;
      handle.setPointerCapture(e.pointerId);
      const rect = content.getBoundingClientRect();
      const startX = e.clientX;
      const startY = e.clientY;
      let latest: Frame = { ...frame, maximized: false };
      const move = (ev: PointerEvent): void => {
        // The window is centred by width: the edge follows the cursor, so the offset doubles; at the top the window is anchored.
        const width = edge === 's' ? rect.width : Math.max(MinWidth, rect.width + (ev.clientX - startX) * 2);
        const height = edge === 'e' ? rect.height : Math.max(MinHeight, rect.height + (ev.clientY - startY));
        latest = { width: Math.round(width), height: Math.round(height), maximized: false };
        setFrame(latest);
      };
      const up = (): void => {
        handle.removeEventListener('pointermove', move);
        handle.removeEventListener('pointerup', up);
        handle.removeEventListener('pointercancel', up);
        save(latest);
      };
      handle.addEventListener('pointermove', move);
      handle.addEventListener('pointerup', up);
      handle.addEventListener('pointercancel', up);
    },
    [frame],
  );

  const sized = frame.maximized || frame.width !== null || frame.height !== null;
  const width = frame.maximized ? MaxWidthCss : frame.width === null ? DefaultWidthCss : `min(${String(frame.width)}px, ${MaxWidthCss})`;
  const height = frame.maximized ? MaxHeightCss : frame.height === null ? undefined : `min(${String(frame.height)}px, ${MaxHeightCss})`;
  const contentStyle = {
    width,
    maxWidth: MaxWidthCss,
    // Mantine gives the window flex: 0 0 var(--modal-size) — without this the width from `width` is ignored.
    flex: 'none',
    height,
    display: 'flex',
    flexDirection: 'column',
    position: 'relative',
    overflow: 'hidden',
    // The height of the scrollable step 1 panes grows with the window (it used to be a fixed 52vh).
    '--pi-wizard-pane-h': sized ? `calc(${height ?? '72dvh'} - 300px)` : '52vh',
  } as CSSProperties;

  return { maximized: frame.maximized, contentStyle, toggleMaximized, startResize };
}

const HandleBase: CSSProperties = { position: 'absolute', zIndex: 5, touchAction: 'none' };
const Handles: readonly { readonly edge: ResizeEdge; readonly style: CSSProperties }[] = [
  { edge: 'e', style: { ...HandleBase, top: 0, right: 0, bottom: 12, width: 8, cursor: 'ew-resize' } },
  { edge: 's', style: { ...HandleBase, left: 0, right: 12, bottom: 0, height: 8, cursor: 'ns-resize' } },
  { edge: 'se', style: { ...HandleBase, right: 0, bottom: 0, width: 16, height: 16, cursor: 'nwse-resize' } },
];

/** Edges and corner for mouse/touch; from the keyboard the size is changed by the "expand" button. Only when not expanded. */
export function ResizeHandles({ frame }: { readonly frame: WizardFrame }): JSX.Element | null {
  if (frame.maximized) {
    return null;
  }
  return (
    <>
      {Handles.map((h) => (
        <div
          key={h.edge}
          style={h.style}
          aria-hidden="true"
          data-wizard-resize={h.edge}
          onPointerDown={(e) => frame.startResize(h.edge, e)}
        />
      ))}
    </>
  );
}

export function MaximizeButton({ frame }: { readonly frame: WizardFrame }): JSX.Element {
  const label = frame.maximized ? t('piWizard.restore') : t('piWizard.maximize');
  return (
    <Hint label={label}>
      <ActionIcon
        variant="subtle"
        color="gray"
        onClick={frame.toggleMaximized}
        aria-label={label}
        data-wizard-maximize=""
      >
        <span aria-hidden="true">{frame.maximized ? '❐' : '□'}</span>
      </ActionIcon>
    </Hint>
  );
}
