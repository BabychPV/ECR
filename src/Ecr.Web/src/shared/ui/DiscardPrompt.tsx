import { useEffect, useId, useRef, type JSX } from 'react';
import { Button, Group, Text } from '@mantine/core';
import { hasText, t } from '@/shared/i18n';

/**
 * The «Discard changes?» row inside a dialog (`dialogGuard.tsx`).
 *
 * ⚠ A separate module loaded when the dialog OPENS, not with the route: the question is rarely needed, and the route budget
 * (`D-132`, 250 KB gzip) in `DocumentPage`/`TemplateVersionPage` is used up to within hundreds of bytes.
 */
export function DiscardPrompt({ onKeep, onDiscard }: { readonly onKeep: () => void; readonly onDiscard: () => void }): JSX.Element {
  const keep = useRef<HTMLButtonElement>(null);
  const titleId = useId();

  useEffect(() => {
    keep.current?.focus();
  }, []);

  return (
    <div className="ecr-dlg-discard" role="group" aria-labelledby={titleId} data-testid="dialog-discard" data-dialog-no-enter>
      <Text id={titleId} size="sm" fw={600} role="alert">
        {hasText('dialog.discardTitle') ? t('dialog.discardTitle') : 'Discard unsaved changes?'}
      </Text>
      <Text size="sm" c="dimmed">
        {hasText('dialog.discardText') ? t('dialog.discardText') : 'What you entered in this dialog will be lost.'}
      </Text>
      <Group justify="flex-end" gap="xs">
        <Button ref={keep} variant="default" onClick={onKeep} data-testid="dialog-keep-editing">
          {hasText('dialog.keepEditing') ? t('dialog.keepEditing') : 'Keep editing'}
        </Button>
        <Button color="statusError" onClick={onDiscard} data-testid="dialog-discard-confirm">
          {hasText('dialog.discard') ? t('dialog.discard') : 'Discard'}
        </Button>
      </Group>
    </div>
  );
}
