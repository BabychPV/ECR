import { useCallback, type JSX, type ReactElement, type ReactNode } from 'react';
import { Group, Modal, type GroupProps, type ModalProps } from '@mantine/core';
import { EcrApiError } from '@/api/client';
import { submitOnEnter } from './dialogEnter';
import { useDialogGuard } from './dialogGuard';

export { submitOnEnter, useDialogGuard };
import { Hint } from './Hint';
import { problemText } from './problemText';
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

  /**
   * ✎ fx-dialogs-lows (AC-2): зміна значення скидає «висоту лише вгору» — діалог може стиснутись, коли майстер перейшов
   * на коротший крок. Без пропа висота, як і доти, не зменшується, поки діалог відкритий.
   */
  readonly resetKey?: string | number | undefined;
};

function joined(own: string, theirs: unknown): string {
  return typeof theirs === 'string' && theirs.length > 0 ? `${own} ${theirs}` : own;
}

export function FormModal({ dirty, guard = true, resetKey, onClose, opened, children, classNames, ...rest }: FormModalProps): JSX.Element {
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
  }, [resetKey]);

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
        onClickCapture={shell.onClickCapture}
        onKeyDownCapture={shell.onKeyDownCapture}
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
export type DialogFooterProps = GroupProps & { readonly children: ReactNode };

export function DialogFooter({ children, ...rest }: DialogFooterProps): JSX.Element {
  return (
    <Group justify="flex-end" gap="xs" {...rest} className={joined('ecr-dlg-footer', rest.className)} data-dialog-footer>
      {children}
    </Group>
  );
}

// ⚠ `DisabledReason` і `fieldProblem` живуть тут, а не окремими модулями: кожен окремий чанк — ще одне ім'я в карті
// залежностей точки входу, а маршрути на межі бюджету D-132 (`DocumentPage` — у сотні байтів).

/**
 * Відмова сервера, яку показують БІЛЯ ПОЛЯ форми, а не тостом (AC-2 картки `integ-fx-ui-dialogs-fields`; тестер
 * 06.12: «помилки лише тостом після Save, тост перекриває підпис» — B-03, C-03, C-05).
 *
 * ⚠ Лише відмови про ВВЕДЕНЕ (`400`, `409`, `422`): «немає права», збій мережі чи `500` до поля не належать і
 * лишаються тостом (`showApiError`). `field` — розширення відповіді `field` (так сервер називає хибне поле:
 * `DataSourceHandlers`, `GasCompositionService`…), `null` — сервер поля не назвав; форма тоді ставить текст під
 * головне поле.
 */
export interface FieldProblem {
  readonly field: string | null;
  readonly message: string;

  /** Стабільний код відмови (`ECR-PWD-0422`…): форма за ним вирішує, під яке поле, коли сервер поля не назвав. */
  readonly code: string;

  /** Ключ каталогу відмови (`err.ECR-USR-0422.emailInvalid`…) — точніша адреса поля, ніж код; `null` — немає. */
  readonly messageKey: string | null;
}

export function fieldProblem(error: unknown): FieldProblem | null {
  if (!(error instanceof EcrApiError)) return null;
  const { status } = error.problem;
  if (status !== 400 && status !== 409 && status !== 422) return null;

  const shown = problemText(error);
  const field = error.problem.extensions2?.['field'];
  const key = error.problem.extensions2?.['messageKey'];

  return {
    field: typeof field === 'string' && field.length > 0 ? field : null,
    message: shown.detail ?? shown.title,
    code: error.problem.errorCode,
    messageKey: typeof key === 'string' && key.length > 0 ? key : null,
  };
}

/**
 * Вимкнена кнопка з поясненням «чому» (AC-2 картки `integ-fx-ui-dialogs-fields`; A-18 «Next вимкнений без
 * підказки», A-26 «Reject вимкнена при порожній причині без підказки»; `08-ux.md`: «вимкнено — з поясненням чому»).
 *
 * ⚠ Вимкнена кнопка не отримує ні наведення, ні фокуса, тож підказку несе обгортка: вона в порядку `Tab`, доки
 * кнопка вимкнена, і зникає, щойно причина знята (`reason = null`) — увімкнена кнопка підказки «чому ні» не має.
 */
export function DisabledReason({
  reason,
  children,
}: {
  /** Чому кнопка вимкнена (уже перекладене) або `null` — кнопка доступна. */
  readonly reason: string | null;
  readonly children: ReactElement;
}): JSX.Element {
  const active = reason !== null && reason.length > 0;

  // ⛔ Розмітка ОДНА в обох станах: умовна обгортка перемонтовувала б кнопку при кожному перемиканні (фокус і
  // посилання на вузол губилися б — B145-зонд `closedDialogConfirm.test.tsx` тримає саме вузол кнопки).
  return (
    <Hint label={active ? reason : ''} focusable={active} disabled={!active}>
      <span className="ecr-disabled-reason" data-disabled-reason={active ? '' : undefined}>
        {children}
      </span>
    </Hint>
  );
}
