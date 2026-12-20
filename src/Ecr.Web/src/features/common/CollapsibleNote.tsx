import { useId, useState, type JSX, type ReactNode } from 'react';
import { Box, Group, Text, UnstyledButton } from '@mantine/core';
import { t } from '@/shared/i18n';
import { useSession } from '@/shared/session/useSession';
import './collapsibleNote.css';

/** Collapse memory key: separate per person and per note. */
export function noteStorageKey(noteId: string, userId: number | undefined): string {
  return `ecr.note.${noteId}.${userId === undefined ? 'anon' : String(userId)}`;
}

/** Collapsed? `null` — the person has not chosen yet (or storage is unavailable: private window, site blocked). */
export function readNoteCollapsed(key: string): boolean | null {
  try {
    const value = window.localStorage.getItem(key);

    return value === null ? null : value === '1';
  } catch {
    return null;
  }
}

export function writeNoteCollapsed(key: string, collapsed: boolean): void {
  try {
    window.localStorage.setItem(key, collapsed ? '1' : '0');
  } catch {
    // Storage is unavailable — the choice holds until the end of the page session, and it is not an error for the person.
  }
}

/**
 * ✎ fg6 (human 08.11: "this part must not take up the whole window and must be collapsible"): a note or
 * an info panel — compact (≤ ~2 lines at 1335 px), collapsible, collapsed it shows ONE summary line.
 * The choice is remembered per person (`localStorage`, with `try/catch` — the page works without storage too).
 *
 * ⚠ Not `shared/ui`: another session (the grid) is working there now. Move it when neighbouring screens want the same.
 */
export function CollapsibleNote({
  noteId,
  summary,
  children,
  defaultCollapsed = false,
}: {
  /** Stable identifier of the note (part of the memory key). */
  readonly noteId: string;
  /** One line visible even when collapsed. */
  readonly summary: string;
  /** Details — up to ~2 lines. */
  readonly children: ReactNode;
  readonly defaultCollapsed?: boolean;
}): JSX.Element {
  const userId = useSession().data?.userId;
  const key = noteStorageKey(noteId, userId);
  const [chosen, setChosen] = useState<{ key: string; collapsed: boolean } | null>(null);
  const collapsed = chosen?.key === key ? chosen.collapsed : (readNoteCollapsed(key) ?? defaultCollapsed);
  const bodyId = useId();

  const toggle = (): void => {
    writeNoteCollapsed(key, !collapsed);
    setChosen({ key, collapsed: !collapsed });
  };

  return (
    <Box className="ecr-note" data-note={noteId} data-collapsed={collapsed ? 'true' : 'false'} mb="xs">
      <Group gap="xs" wrap="nowrap" align="flex-start">
        <UnstyledButton
          className="ecr-note-toggle"
          aria-expanded={!collapsed}
          aria-controls={bodyId}
          onClick={toggle}
          title={collapsed ? t('common.noteExpand') : t('common.noteCollapse')}
        >
          <span aria-hidden="true" className="ecr-note-chevron">
            {collapsed ? '▸' : '▾'}
          </span>
          <Text span size="sm" fw={500} className="ecr-note-summary">
            {summary}
          </Text>
        </UnstyledButton>
      </Group>
      <Text id={bodyId} size="xs" c="dimmed" hidden={collapsed} className="ecr-note-body">
        {children}
      </Text>
    </Box>
  );
}
