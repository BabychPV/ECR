import type { JSX, ReactElement } from 'react';
import { Hint } from './Hint';
import './DisabledReason.css';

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
