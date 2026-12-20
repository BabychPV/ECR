import { useEffect, useRef, useState, type CSSProperties, type DragEvent, type JSX, type ReactNode } from 'react';
import { ActionIcon, Box, Group } from '@mantine/core';
import { t } from '@/shared/i18n';

/**
 * Dragging of list rows (`ФВ-2.6`) and its accessible alternative.
 *
 * ⛔ Dragging is NOT the only way. WCAG 2.5.7 requires for every action
 * by dragging a single-pointer alternative, and 2.1.1 — from the keyboard.
 * Both are given by a pair of "up/down" buttons: ordinary buttons, a Tab stop,
 * `Enter`/`Space`, an accessible name with the element name. The drag handle
 * is therefore hidden from the reader (`aria-hidden`) — it duplicates the buttons for the mouse.
 *
 * ⚠ Native HTML5 drag-and-drop without libraries: we do not install new packages in the line
 * (`CLAUDE.md`, the subagent contract), and only the rows of one table
 * need to be reordered.
 */

interface DragState {
  readonly from: number | null;
  readonly over: number | null;
}

const Idle: DragState = { from: null, over: null };

/** The highlight of the place where the element will drop. */
const DropTargetStyle: CSSProperties = {
  outline: '2px dashed var(--mantine-primary-color-filled)',
  outlineOffset: -2,
};

export interface DragReorder {
  /** Properties of the target row (`<tr>`). */
  readonly targetProps: (index: number) => {
    onDragOver?: (event: DragEvent<HTMLElement>) => void;
    onDrop?: (event: DragEvent<HTMLElement>) => void;
    style?: CSSProperties;
    'data-drop-target'?: 'true';
  };
  /** Properties of the handle that is dragged. */
  readonly handleProps: (index: number) => {
    draggable: boolean;
    onDragStart?: (event: DragEvent<HTMLElement>) => void;
    onDragEnd?: () => void;
  };
}

/**
 * The drag state for one list.
 *
 * @param onMove Called with the "from" and "to" positions after the drop.
 * @param enabled `false` — nothing is dragged (no right, a write is in progress).
 */
export function useDragReorder(onMove: (from: number, to: number) => void, enabled: boolean): DragReorder {
  const [state, setState] = useState<DragState>(Idle);

  return {
    targetProps: (index) => {
      if (!enabled) return {};

      return {
        onDragOver: (event) => {
          // ⚠ Only our own drag: text or a file dropped from outside is not a target.
          if (state.from === null) return;
          event.preventDefault();
          if (event.dataTransfer !== null) event.dataTransfer.dropEffect = 'move';
          if (state.over !== index) setState({ from: state.from, over: index });
        },
        onDrop: (event) => {
          if (state.from === null) return;
          event.preventDefault();
          const from = state.from;
          setState(Idle);
          if (from !== index) onMove(from, index);
        },
        ...(state.from !== null && state.over === index && state.from !== index
          ? { style: DropTargetStyle, 'data-drop-target': 'true' as const }
          : {}),
      };
    },
    handleProps: (index) => {
      if (!enabled) return { draggable: false };

      return {
        draggable: true,
        onDragStart: (event) => {
          if (event.dataTransfer !== null) {
            event.dataTransfer.effectAllowed = 'move';
            // ⚠ Firefox does not start a drag without data in `dataTransfer`.
            event.dataTransfer.setData('text/plain', String(index));
          }
          setState({ from: index, over: null });
        },
        onDragEnd: () => setState(Idle),
      };
    },
  };
}

interface ReorderCellProps {
  readonly index: number;
  readonly count: number;
  /** The element name for the accessible name of the buttons. */
  readonly name: string;
  readonly disabled: boolean;
  readonly onMove: (from: number, to: number) => void;
  readonly drag: DragReorder;
  /** An explanation why the buttons are disabled (`aria-describedby`). */
  readonly describedBy?: string;
}

/** The drag handle and the "up/down" buttons for one list row. */
export function ReorderCell({
  index,
  count,
  name,
  disabled,
  onMove,
  drag,
  describedBy,
}: ReorderCellProps): JSX.Element {
  const handle = drag.handleProps(index);

  // ⛔ Focus follows the element and does not stay in place (WCAG 2.4.3). During
  // a write the buttons are `disabled` — the browser removes focus from them; after the reorder
  // React moves the row in the DOM — and focus falls to `<body>`. Without this
  // a keyboard user would look for the row anew from the page start after every "↓".
  // So we remember the pressed direction and, as soon as the buttons are
  // available again, put focus on the same button in the new position; at the edge of
  // the list (it is disabled there) — on the neighbouring one.
  const up = useRef<HTMLButtonElement>(null);
  const down = useRef<HTMLButtonElement>(null);
  const pressed = useRef<'up' | 'down' | null>(null);

  useEffect(() => {
    if (pressed.current === null || disabled) return;
    const wanted = pressed.current === 'up' ? up.current : down.current;
    const other = pressed.current === 'up' ? down.current : up.current;
    pressed.current = null;
    const target = wanted !== null && !wanted.disabled ? wanted : other;
    if (target !== null && !target.disabled) target.focus();
  }, [index, disabled]);

  const move = (direction: 'up' | 'down'): void => {
    pressed.current = direction;
    onMove(index, direction === 'up' ? index - 1 : index + 1);
  };

  return (
    <Group gap="xs" wrap="nowrap">
      <Box
        component="span"
        aria-hidden="true"
        data-reorder-handle={index}
        title={disabled ? undefined : t('reorder.handle')}
        px="xs"
        style={{ cursor: handle.draggable ? 'grab' : 'default', userSelect: 'none' }}
        {...handle}
      >
        ⠿
      </Box>
      <ActionIcon
        ref={up}
        size="sm"
        variant="subtle"
        aria-label={t('reorder.moveUp', { name })}
        aria-describedby={describedBy}
        disabled={disabled || index === 0}
        onClick={() => move('up')}
      >
        ↑
      </ActionIcon>
      <ActionIcon
        ref={down}
        size="sm"
        variant="subtle"
        aria-label={t('reorder.moveDown', { name })}
        aria-describedby={describedBy}
        disabled={disabled || index === count - 1}
        onClick={() => move('down')}
      >
        ↓
      </ActionIcon>
    </Group>
  );
}

/**
 * A list whose rows can be reordered: holds the drag state of one
 * list and passes it to each row (the hook cannot be called in the page render
 * loop, so the state lives here).
 */
export function ReorderableRows<T>({
  items,
  enabled,
  onMove,
  children,
}: {
  readonly items: readonly T[];
  readonly enabled: boolean;
  readonly onMove: (from: number, to: number) => void;
  readonly children: (item: T, index: number, drag: DragReorder) => ReactNode;
}): JSX.Element {
  const drag = useDragReorder(onMove, enabled);

  return <>{items.map((item, index) => children(item, index, drag))}</>;
}
