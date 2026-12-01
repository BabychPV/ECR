import { Suspense, lazy, useRef, useState, type JSX } from 'react';
import { Menu } from '@mantine/core';
import type { DocumentSummary } from '@/api/types';
import { can, useSession } from '@/shared/session/useSession';
import { t } from '@/shared/i18n';
import { hasDocumentGrant } from './projectGrant';
import { MigrateDocumentVersionPermission } from './versionMigrationApi';

/**
 * Сам діалог — окремим чанком.
 *
 * ⛔ Не «про запас»: із діалогом у статичному графі маршрут `DocumentPage`
 * виходив на 255.4 КБ gzip при межі 250 (`D-132`, `check-bundle-budget.mjs`) —
 * `SegmentedControl`, `Table` і сам діалог потрібні лише тому, хто відкрив
 * перенос. Стиль — `loadX`/`lazy(async () => ...)`, як у `DocumentPage.tsx`.
 */
const loadVersionMigrationHost = () => import('./VersionMigrationHost');
const VersionMigrationHost = lazy(loadVersionMigrationHost);

interface VersionMigrationActionArgs {
  readonly documentId: number;

  /** `undefined` — документ ще не приїхав: пункту немає. */
  readonly document: DocumentSummary | undefined;
}

interface VersionMigrationAction {
  /** Пункт меню «More» сторінки документа; `null`, якщо права немає. */
  readonly menuItem: JSX.Element | null;

  /** Діалог — окремо від пункту: меню розмонтовує вміст, щойно закривається. */
  readonly dialog: JSX.Element | null;
}

/**
 * «Перенести на нову версію шаблону» (ФВ-7.5): пункт меню за правом
 * `Template.Edit` і лінивий діалог сухого прогону й переносу
 * (`VersionMigrationDialog.tsx`).
 *
 * ⚠ Діалог монтується лише відкритим і розмонтовується при закритті — кожне
 * відкриття починає з чистого вибору й без звіту.
 */
export function useVersionMigrationAction({ documentId, document }: VersionMigrationActionArgs): VersionMigrationAction {
  const session = useSession();
  const [opened, setOpened] = useState(false);

  // ✎ b18 D-132: задача переносу, її завершення й сам діалог живуть у `VersionMigrationHost` (окремий чанк, D-2): хост
  // лишається змонтованим після першого відкриття, тож завершення переживає закриття діалогу.
  const [everOpened, setEverOpened] = useState(false);
  if (opened && !everOpened) setEverOpened(true);
  // P3 (AU-13 pass B): діалог розмонтовується одразу, а пункт меню зникає разом із меню - Esc лишав фокус на BODY.
  // Тригер - кнопка меню, з якого відкрито діалог (`aria-labelledby` випадного списку Mantine); йому й повертаємо фокус.
  const trigger = useRef<HTMLElement | null>(null);

  // ⛔ L1-08 (HU-11 Q3=A): дзеркало сервера — `Template.Edit` І грант Manage на проєкт документа.
  const allowed =
    can(session.data, MigrateDocumentVersionPermission)
    && document !== undefined
    && hasDocumentGrant(session.data, document, 'Manage')
    // P-1129-ACCESS: перенос версії — дія над проєктом: у режимі власника лише той, хто бачить усі документи.
    && (document.documentAccessMode !== 'OwnerScoped' || document.myAccess === 'ViewAll' || can(session.data, 'Document.ViewAll'));

  const menuItem = allowed ? (
    <Menu.Item
      onClick={(event) => {
        const menu = event.currentTarget.closest('[role="menu"]')?.getAttribute('aria-labelledby');
        trigger.current = menu == null ? null : window.document.getElementById(menu);
        setOpened(true);
      }}
      onPointerEnter={() => void loadVersionMigrationHost()}
      data-migrate-version=""
    >
      {t('documents.migrateVersion')}
    </Menu.Item>
  ) : null;

  const dialog = everOpened ? (
    <Suspense fallback={null}>
      <VersionMigrationHost
        documentId={documentId}
        opened={opened}
        allowed={allowed}
        trigger={trigger}
        onOpenedChange={setOpened}
      />
    </Suspense>
  ) : null;

  return { menuItem, dialog };
}
