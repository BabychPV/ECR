import { useState, type JSX } from 'react';
import { Button, Group, Modal, TextInput } from '@mantine/core';
import { rawJobId } from '@/features/workflow/jobLabel';
import { t } from '@/shared/i18n';

/**
 * "Find a job by id" — the second action of the jobs screen (UI-28).
 *
 * ⚠ Before UI-28 the identifier field stood above the journal, and the screen began with
 * a field, not a list. The mockup (`screens-ops.js` `/admin/jobs`) has no field
 * at all — a job is opened by a row. But the identifier still arrives
 * pasted from someone else's message ("look at why it failed"), so the search by
 * it stayed — as a dialog from the header, not a field above the table.
 *
 * ⚠ A LAZY chunk: the dialog is rarely needed.
 *
 * ⛔ Enter in the field does the same as the button: the identifier is most often
 * pasted, and the natural next move is Enter, not the mouse.
 */
export default function FindJobModal({
  onPick,
  onClose,
}: {
  readonly onPick: (jobId: string) => void;
  readonly onClose: () => void;
}): JSX.Element {
  const [input, setInput] = useState('');

  const pick = (): void => {
    if (input.trim().length === 0) return;
    onPick(rawJobId(input));
  };

  return (
    <Modal opened onClose={onClose} title={t('jobs.findById')}>
      <TextInput
        label={t('jobs.id')}
        placeholder={t('jobs.pick')}
        description={t('jobs.pickHint')}
        value={input}
        onChange={(event) => setInput(event.currentTarget.value)}
        onKeyDown={(event) => {
          if (event.key === 'Enter') pick();
        }}
        data-autofocus
      />

      <Group justify="flex-end" mt="md">
        <Button variant="default" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        <Button disabled={input.trim().length === 0} onClick={pick}>
          {t('jobs.watch')}
        </Button>
      </Group>
    </Modal>
  );
}
