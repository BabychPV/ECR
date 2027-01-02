import { useRef, type JSX, type ReactNode } from 'react';
import { Badge, Menu, Tabs } from '@mantine/core';
import { t } from '@/shared/i18n';
import { badgeLook, StatusBadge } from '@/shared/ui/StatusBadge';
import { useTabStrip } from '@/shared/ui/useTabStrip';
import { useNeedsInputSummary } from '@/features/grid/needsInputState';
import './documentSheetStrip.css';

export interface SheetStripItem {
  readonly code: string;
  readonly name: string;
  /** `null`: not known yet (the year of the sheet is still being read) - no state is shown rather than that of one month. */
  readonly state: string | null;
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

  const previous = neighbourSheet(sheets, activeCode, -1);
  const next = neighbourSheet(sheets, activeCode, 1);

  const edges = useTabStrip(list, activeCode, sheets.length);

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
              rightSection={<SheetState state={s.state} />}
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
            {s.name} <SheetState state={s.state} />
            {/* ✎ DOCUX L2 (§4.4): empty required cells of the open sheet (mounted tables) — as a number on the tab. */}
            {s.code === activeCode && needs.count > 0 && <NeedsInputTabBadge count={needs.count} blocking={needs.blocking > 0} />}
          </Tabs.Tab>
        ))}
      </Tabs.List>

      {children !== undefined && children !== null && <div className="doc-sheet-scroll">{children}</div>}
    </div>
  );
}

/** The state of a sheet; while it is not known, its place is kept, so the tabs do not move when it comes. */
function SheetState({ state }: { readonly state: string | null }): JSX.Element {
  return state === null ? <span className="doc-sheet-state-pending" data-sheet-state-pending="" /> : <StatusBadge kind="sheet" state={state} />;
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
