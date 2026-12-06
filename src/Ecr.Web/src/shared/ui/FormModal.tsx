import { useCallback, type JSX, type ReactNode } from 'react';
import { Group, Modal, type GroupProps, type ModalProps } from '@mantine/core';
import { submitOnEnter } from './dialogEnter';
import { useDialogGuard } from './dialogGuard';
import './FormModal.css';

/**
 * Оболонка діалогу з формою (G1, AC-1/AC-3 картки `integ-fx-ui-dialogs-fields`). Ті самі пропи, що в `Modal`, тож
 * заміна — один імпорт; додає:
 * - `Enter` у полі = основна дія (`dialogEnter.ts`; textarea — `Ctrl+Enter`);
 * - `Esc`, фон, хрестик із НЕзбереженим введеним → «Відкинути зміни?» (`dialogGuard.tsx`);
 * - висоту, що не зменшується, поки діалог відкритий: зниклий банер-підказка не тягне футер угору з-під курсора
 *   (B-02, «Save їде з-під курсора»);
 * - липкий футер `DialogFooter`: кнопки видно на 1366×768, навіть коли форма довша за екран (B-04, B-05).
 *
 * ⚠ Висота — лише вгору і лише поки відкрито: діалог, що виріс (з'явилась помилка), не стрибає назад, коли вона
 * зникає; наступне відкриття міряє заново. Межа — висота екрана (`--modal-y-offset` Mantine), далі тіло прокручується.
 */
export type FormModalProps = ModalProps & {
  /** Точна ознака незбереженого; без неї — «було введення в поля після відкриття». */
  readonly dirty?: boolean | undefined;

  /** `false` — без питання «Відкинути зміни?» (діалог без власних даних або зі своїм питанням, як `Wizard`). */
  readonly guard?: boolean | undefined;
};

function joined(own: string, theirs: unknown): string {
  return typeof theirs === 'string' && theirs.length > 0 ? `${own} ${theirs}` : own;
}

export function FormModal({ dirty, guard = true, onClose, opened, children, classNames, ...rest }: FormModalProps): JSX.Element {
  const shell = useDialogGuard({ opened, onClose, guard, dirty });
  const given = (typeof classNames === 'object' && classNames !== null ? classNames : {}) as Record<string, unknown>;

  /*
   * ⛔ Зворотний `ref`, а не ефект на `opened`: вміст `Modal` монтується на наступному кадрі переходу, тож ефект на
   * відкриття ще не бачив би вузла. Прибирання (React 19) знімає спостерігача й мінімальну висоту.
   */
  const ratchet = useCallback((node: HTMLDivElement | null) => {
    if (node === null) return undefined;
    const content = node.closest<HTMLElement>('.ecr-dlg-content');
    if (content === null || typeof ResizeObserver === 'undefined') return undefined;

    let highest = 0;
    const observer = new ResizeObserver(() => {
      // ⚠ `offsetHeight`, а не `getBoundingClientRect`: перехід відкриття масштабує вікно (`pop`).
      const height = content.offsetHeight;
      if (height <= highest) return;
      highest = height;
      content.style.minHeight = `min(${String(height)}px, calc(100dvh - var(--modal-y-offset, 5dvh) * 2))`;
    });
    observer.observe(node);

    return () => {
      observer.disconnect();
      content.style.minHeight = '';
    };
  }, []);

  return (
    <Modal
      onKeyDown={submitOnEnter}
      {...rest}
      opened={opened}
      onClose={shell.requestClose}
      classNames={{
        ...given,
        content: joined('ecr-dlg-content', given['content']),
        body: joined('ecr-dlg-body', given['body']),
      }}
    >
      <div
        ref={ratchet}
        className="ecr-dlg-fill"
        onInputCapture={shell.onInputCapture}
        onChangeCapture={shell.onChangeCapture}
        data-dialog-shell
      >
        {children}
      </div>
      {shell.prompt}
    </Modal>
  );
}

/**
 * Рядок кнопок діалогу: праворуч, основна — остання. У `FormModal` (і `ResizableModal`) — липкий унизу видимої
 * області й притиснутий до низу вікна; поза діалогом — звичайний `Group`.
 */
export function DialogFooter({ children, ...rest }: GroupProps & { readonly children: ReactNode }): JSX.Element {
  return (
    <Group justify="flex-end" gap="xs" {...rest} className={joined('ecr-dlg-footer', rest.className)} data-dialog-footer>
      {children}
    </Group>
  );
}
