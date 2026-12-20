import type { JSX } from 'react';
import { Modal } from '@mantine/core';
import { DiscardPrompt } from '@/shared/ui/DiscardPrompt';

/** The «Discard changes?» prompt — a separate chunk: needed only when the editor has an unsaved draft. */
export function DiscardModal({ onKeep, onDiscard }: { readonly onKeep: () => void; readonly onDiscard: () => void }): JSX.Element {
  return (
    <Modal opened onClose={onKeep} withCloseButton={false} size="sm" centered title={null}>
      <DiscardPrompt onKeep={onKeep} onDiscard={onDiscard} />
    </Modal>
  );
}
