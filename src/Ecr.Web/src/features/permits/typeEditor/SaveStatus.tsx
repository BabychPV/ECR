import type { JSX } from 'react';
import { Anchor, Text } from '@mantine/core';
import { language, t } from '@/shared/i18n';
import type { SaveState } from './editorContext';

/** Time "HH:MM" in the user's language. */
export function clockTime(at: Date): string {
  return at.toLocaleTimeString(language(), { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
}

export interface SaveStatusProps {
  readonly save: SaveState;
  /** Last change on the server (for the "idle" state). */
  readonly updatedAt: string | null;
  /** How many defects prevent saving (see `validateDraft`). */
  readonly problemCount: number;
  readonly onRetry: () => void;
  readonly onReload: () => void;
}

/**
 * Save status line in the header (mockup: "N unpublished changes" / "Saved HH:MM"): `role="status"`,
 * so changes are announced politely. States — from `useTypeEditor`: an edit waits, a request is in flight, saved,
 * failed (with "Retry"), conflict (with "Reload").
 */
export function SaveStatus({ save, updatedAt, problemCount, onRetry, onReload }: SaveStatusProps): JSX.Element {
  let text: string;
  let action: JSX.Element | null = null;

  switch (save.kind) {
    case 'saving':
      text = t('permits.editor.save.saving');
      break;
    case 'dirty':
      text =
        problemCount > 0
          ? t('permits.editor.save.blocked', { count: save.count, problems: problemCount })
          : t('permits.editor.save.unsaved', { count: save.count });
      break;
    case 'failed':
      text = t('permits.editor.save.unsaved', { count: save.count });
      action = (
        <Anchor component="button" type="button" size="sm" onClick={onRetry}>
          {t('permits.editor.save.retry')}
        </Anchor>
      );
      break;
    case 'conflict':
      text = t('permits.editor.save.conflict');
      action = (
        <Anchor component="button" type="button" size="sm" onClick={onReload}>
          {t('permits.editor.save.reload')}
        </Anchor>
      );
      break;
    case 'saved':
      text = t('permits.editor.save.saved', { time: clockTime(save.at) });
      break;
    default:
      text = updatedAt === null ? t('permits.editor.save.savedNoTime') : t('permits.editor.save.saved', { time: clockTime(new Date(updatedAt)) });
  }

  return (
    <Text size="sm" c="dimmed" role="status" component="span">
      {text}
      {action !== null && <> · {action}</>}
    </Text>
  );
}
