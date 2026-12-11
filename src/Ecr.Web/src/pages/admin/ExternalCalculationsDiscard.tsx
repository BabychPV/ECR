import type { JSX } from 'react';
import { Modal } from '@mantine/core';
import { DiscardPrompt } from '@/shared/ui/DiscardPrompt';

/** Запит «Відкинути зміни?» — окремий чанк: потрібен лише коли в редакторі є незбережена чернетка. */
export function DiscardModal({ onKeep, onDiscard }: { readonly onKeep: () => void; readonly onDiscard: () => void }): JSX.Element {
  return (
    <Modal opened onClose={onKeep} withCloseButton={false} size="sm" centered title={null}>
      <DiscardPrompt onKeep={onKeep} onDiscard={onDiscard} />
    </Modal>
  );
}
