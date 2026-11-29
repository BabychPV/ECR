import { useEffect, useRef, useState, type JSX, type KeyboardEvent, type PointerEvent } from 'react';
import { t } from '@/shared/i18n';

/**
 * ✎ integ-ux-inspector-textsize-required AC-0 (людина 29.11, doc 96 Other Equipment, Issues 364: «потрібно, щоб ця
 * область зсувалася по горизонталі, бо не зручно дивитися»): лівий край інспектора тягнеться мишею (і стрілками з
 * клавіатури — `role="separator"`), ширина — між мінімумом і 60 % вікна, запам'ятовується в цьому браузері.
 *
 * Ширина — змінна CSS `--ecr-insp-width` на `<html>`: її читають і сам інспектор, і відступ робочої області
 * (`inspector.css`), тож сітка звужується разом із ним, а не ховається під ним.
 */
export const InspectorWidthKey = 'ecr.inspector.width';
export const InspectorMinWidth = 280;
export const InspectorDefaultWidth = 320;
const InspectorMaxWidthPx = 720;
/** Крок стрілки з клавіатури. */
export const InspectorWidthStep = 16;

export function inspectorMaxWidth(viewport: number): number {
  return Math.max(InspectorMinWidth, Math.min(InspectorMaxWidthPx, Math.round(viewport * 0.6)));
}

export function clampInspectorWidth(width: number, viewport: number): number {
  if (!Number.isFinite(width)) return InspectorDefaultWidth;
  return Math.min(inspectorMaxWidth(viewport), Math.max(InspectorMinWidth, Math.round(width)));
}

export function readInspectorWidth(): number | null {
  try {
    const raw = window.localStorage.getItem(InspectorWidthKey);
    const value = raw === null ? Number.NaN : Number(raw);
    return Number.isFinite(value) ? value : null;
  } catch {
    return null;
  }
}

function writeInspectorWidth(width: number): void {
  try {
    window.localStorage.setItem(InspectorWidthKey, String(width));
  } catch {
    // Сховище недоступне (приватний режим) — ширина діє до перезавантаження.
  }
}

function applyInspectorWidth(width: number): void {
  document.documentElement.style.setProperty('--ecr-insp-width', `${String(width)}px`);
}

/** Ручка зміни ширини на лівому краї інспектора. */
export function InspectorResizeHandle(): JSX.Element {
  const [width, setWidth] = useState(() => clampInspectorWidth(readInspectorWidth() ?? InspectorDefaultWidth, window.innerWidth));
  const dragging = useRef(false);

  useEffect(() => {
    applyInspectorWidth(width);
  }, [width]);

  const commit = (next: number): void => {
    const clamped = clampInspectorWidth(next, window.innerWidth);
    setWidth(clamped);
    writeInspectorWidth(clamped);
  };

  const onPointerDown = (event: PointerEvent<HTMLDivElement>): void => {
    if (event.button !== 0) return;
    event.preventDefault();
    dragging.current = true;
    event.currentTarget.setPointerCapture?.(event.pointerId);
  };
  const onPointerMove = (event: PointerEvent<HTMLDivElement>): void => {
    if (!dragging.current) return;
    setWidth(clampInspectorWidth(window.innerWidth - event.clientX, window.innerWidth));
  };
  const onPointerUp = (event: PointerEvent<HTMLDivElement>): void => {
    if (!dragging.current) return;
    dragging.current = false;
    event.currentTarget.releasePointerCapture?.(event.pointerId);
    commit(window.innerWidth - event.clientX);
  };
  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>): void => {
    // Ручка — на ЛІВОМУ краї: стрілка вліво розширює, вправо — звужує.
    if (event.key === 'ArrowLeft') commit(width + InspectorWidthStep);
    else if (event.key === 'ArrowRight') commit(width - InspectorWidthStep);
    else if (event.key === 'Home') commit(InspectorMinWidth);
    else if (event.key === 'End') commit(inspectorMaxWidth(window.innerWidth));
    else return;
    event.preventDefault();
  };

  return (
    <div
      role="separator"
      aria-orientation="vertical"
      aria-label={t('inspector.resize')}
      title={t('inspector.resize')}
      aria-valuemin={InspectorMinWidth}
      aria-valuemax={inspectorMaxWidth(window.innerWidth)}
      aria-valuenow={width}
      tabIndex={0}
      className="ecr-insp-resize"
      data-inspector-resize=""
      onPointerDown={onPointerDown}
      onPointerMove={onPointerMove}
      onPointerUp={onPointerUp}
      onPointerCancel={onPointerUp}
      onKeyDown={onKeyDown}
    />
  );
}
