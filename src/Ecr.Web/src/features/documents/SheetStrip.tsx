import { useEffect, useRef, useState, type JSX, type ReactNode } from 'react';
import { Badge, Menu, Tabs } from '@mantine/core';
import { t } from '@/shared/i18n';
import { badgeLook, StatusBadge } from '@/shared/ui/StatusBadge';
import { useNeedsInputSummary } from '@/features/grid/needsInputState';
import './documentSheetStrip.css';

export interface SheetStripItem {
  readonly code: string;
  readonly name: string;
  readonly state: string;
}

export interface SheetStripProps {
  readonly sheets: readonly SheetStripItem[];
  readonly activeCode: string | undefined;
  readonly onSelect: (code: string) => void;
  /** ✎ ui-sheet-bottom: on the right in the same row — the table's horizontal scroll (layout A). */
  readonly children?: ReactNode;
}

/** Neighbouring sheet in the given direction; `null` — at the edge (the button is disabled). */
export function neighbourSheet(
  sheets: readonly { readonly code: string }[],
  activeCode: string | undefined,
  step: -1 | 1,
): string | null {
  const index = sheets.findIndex((sheet) => sheet.code === activeCode);
  if (index < 0) return null;
  return sheets[index + step]?.code ?? null;
}

const Chevron = ({ path }: { readonly path: string }): JSX.Element => (
  <svg width={16} height={16} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.75} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true" focusable="false">
    <path d={path} />
  </svg>
);

/**
 * Sheet strip (✎ ui-sheet-focus, C): "‹ ›" on the left, tabs with a shadow on the clipped edge and wheel
 * scrolling, "…" — the list of all sheets with states. The tabs stay a Mantine `role="tablist"` with arrows
 * (roving tabindex) — keyboard navigation is unchanged.
 *
 * ⚠ In "full screen" mode the strip is `inert` together with the whole page: switching between sheets — after exiting.
 */
export function SheetStrip({ sheets, activeCode, onSelect, children }: SheetStripProps): JSX.Element {
  const needs = useNeedsInputSummary();
  const list = useRef<HTMLDivElement>(null);
  const [edges, setEdges] = useState({ left: false, right: false });

  const previous = neighbourSheet(sheets, activeCode, -1);
  const next = neighbourSheet(sheets, activeCode, 1);

  // Shadow state: whether there is something to scroll on each side.
  useEffect(() => {
    const element = list.current;
    if (element === null) return;

    const measure = (): void => {
      const left = element.scrollLeft > 1;
      const right = element.scrollLeft + element.clientWidth < element.scrollWidth - 1;
      setEdges((current) => (current.left === left && current.right === right ? current : { left, right }));
    };

    measure();
    element.addEventListener('scroll', measure, { passive: true });
    const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(measure);
    observer?.observe(element);

    // The mouse wheel over the strip scrolls it sideways (vertical delta → horizontal).
    const onWheel = (event: WheelEvent): void => {
      if (element.scrollWidth <= element.clientWidth || Math.abs(event.deltaY) <= Math.abs(event.deltaX)) return;
      event.preventDefault();
      element.scrollLeft += event.deltaY;
    };
    element.addEventListener('wheel', onWheel, { passive: false });

    return () => {
      element.removeEventListener('scroll', measure);
      element.removeEventListener('wheel', onWheel);
      observer?.disconnect();
    };
  }, [sheets.length]);

  // The active tab is always in the visible zone of the strip.
  // ⛔ PERIODNAV: HORIZONTALLY only, within the strip itself. `scrollIntoView` also scrolled the page: after a period change
  // the strip mounts again, and a tab under the screen edge dragged the page scroll down.
  useEffect(() => {
    const strip = list.current;
    const tab = strip?.querySelector<HTMLElement>('[role="tab"][aria-selected="true"]');
    if (strip === null || strip === undefined || tab === null || tab === undefined) return;

    const tabBox = tab.getBoundingClientRect();
    const tabLeft = tabBox.left - strip.getBoundingClientRect().left + strip.scrollLeft;
    const tabRight = tabLeft + tabBox.width;
    if (tabLeft < strip.scrollLeft) strip.scrollLeft = tabLeft;
    else if (tabRight > strip.scrollLeft + strip.clientWidth) strip.scrollLeft = tabRight - strip.clientWidth;
  }, [activeCode]);

  return (
    <div className="doc-sheet-bar" data-edge-left={edges.left ? '' : undefined} data-edge-right={edges.right ? '' : undefined}>
      <div className="doc-sheet-nav-group">
      <button
        type="button"
        className="doc-sheet-nav"
        disabled={previous === null}
        aria-label={t('documents.sheets.prev')}
        title={t('documents.sheets.prev')}
        data-testid="sheet-prev"
        onClick={() => {
          if (previous !== null) onSelect(previous);
        }}
      >
        <Chevron path="M15 6l-6 6 6 6" />
      </button>
      <button
        type="button"
        className="doc-sheet-nav"
        disabled={next === null}
        aria-label={t('documents.sheets.next')}
        title={t('documents.sheets.next')}
        data-testid="sheet-next"
        onClick={() => {
          if (next !== null) onSelect(next);
        }}
      >
        <Chevron path="M9 6l6 6-6 6" />
      </button>

      <Menu position="top-end" withinPortal returnFocus>
        <Menu.Target>
          <button
            type="button"
            className="doc-sheet-nav"
            aria-label={t('documents.sheets.all')}
            title={t('documents.sheets.all')}
            data-testid="sheet-all"
          >
            <Chevron path="M5 12h.01M12 12h.01M19 12h.01" />
          </button>
        </Menu.Target>
        <Menu.Dropdown mah="60vh" style={{ overflowY: 'auto' }} aria-label={t('documents.sheets.all')}>
          {sheets.map((s) => (
            <Menu.Item
              key={s.code}
              data-active={s.code === activeCode ? '' : undefined}
              fw={s.code === activeCode ? 600 : undefined}
              rightSection={<StatusBadge kind="sheet" state={s.state} />}
              onClick={() => {
                onSelect(s.code);
              }}
            >
              {s.name}
            </Menu.Item>
          ))}
        </Menu.Dropdown>
      </Menu>
      </div>

      <Tabs.List ref={list} className="doc-sheet-strip" aria-label={t('documents.sheets')} data-doc-sheet-strip="">
        {sheets.map((s) => (
          <Tabs.Tab key={s.code} value={s.code} className="doc-sheet-tab">
            {s.name} <StatusBadge kind="sheet" state={s.state} />
            {/* ✎ DOCUX L2 (§4.4): empty required cells of the open sheet (mounted tables) — as a number on the tab. */}
            {s.code === activeCode && needs.count > 0 && <NeedsInputTabBadge count={needs.count} blocking={needs.blocking > 0} />}
          </Tabs.Tab>
        ))}
      </Tabs.List>

      {children !== undefined && children !== null && <div className="doc-sheet-scroll">{children}</div>}
    </div>
  );
}

/** ✎ DOCUX L2: "N" empty required cells on a sheet tab — in the `badgeLook` tone, with an explanation for the screen reader. */
function NeedsInputTabBadge({ count, blocking }: { readonly count: number; readonly blocking: boolean }): JSX.Element {
  const look = badgeLook(blocking ? 'danger' : 'warning');

  return (
    <Badge
      size="xs"
      variant="transparent"
      radius="xs"
      ml="xs"
      c={look.text}
      bg={look.bg}
      title={t('grid.needsInput.counter', { count })}
      aria-label={t('grid.needsInput.counter', { count })}
      data-sheet-needs-input={count}
    >
      {count}
    </Badge>
  );
}
