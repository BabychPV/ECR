import { lazy, Suspense, useState, type JSX } from 'react';
import { Menu } from '@mantine/core';
import { t } from '@/shared/i18n';

/** ✎ 29.11 (document-purge): діалог — окремий чанк; у маршруті лишається лише пункт меню (D-132). */
const loadPurgeDocumentModal = () => import('./PurgeDocumentModal');
const PurgeDocumentModal = lazy(loadPurgeDocumentModal);

/** Право, під яким сервер приймає `POST /api/v1/documents/{id}/purge` (глобальне, лише SystemAdministrator). */
export const PurgeDocumentPermission = 'Project.DeleteWithData';

interface PurgeDocumentActionArgs {
  readonly documentId: number;
  /** Ключ документа; `undefined` — документ ще не приїхав: пункту немає. */
  readonly businessKey: string | undefined;
  /** Чи має сесія право `Project.DeleteWithData`. */
  readonly allowed: boolean;
}

interface PurgeDocumentAction {
  /** Пункт меню «More»; `null`, якщо дії немає. */
  readonly menuItem: JSX.Element | null;
  /** Діалог — ОКРЕМО від пункту: меню розмонтовує свій вміст, щойно закривається (як `useDeleteDocumentAction`). */
  readonly dialog: JSX.Element | null;
}

/**
 * Дія «Видалити документ з даними…» на сторінці документа — для адміністратора, документ будь-якого стану (на відміну
 * від «Видалити чернетку»). Попередній перегляд, причина й набраний ключ — у діалозі.
 */
export function usePurgeDocumentAction({ documentId, businessKey, allowed }: PurgeDocumentActionArgs): PurgeDocumentAction {
  const [opened, setOpened] = useState(false);
  const [everOpened, setEverOpened] = useState(false);
  if (opened && !everOpened) setEverOpened(true);

  const shown = allowed && businessKey !== undefined;

  const menuItem = shown ? (
    <Menu.Item
      color="statusError"
      data-purge-document=""
      onClick={() => setOpened(true)}
      onPointerEnter={() => void loadPurgeDocumentModal()}
    >
      {t('documents.purge.menu')}
    </Menu.Item>
  ) : null;

  const dialog =
    shown && everOpened ? (
      <Suspense fallback={null}>
        <PurgeDocumentModal documentId={documentId} code={businessKey} opened={opened} onClose={() => setOpened(false)} />
      </Suspense>
    ) : null;

  return { menuItem, dialog };
}
