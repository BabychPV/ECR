import { useEffect, useState, type JSX, type ReactNode } from 'react';
import { Button, Textarea } from '@mantine/core';
import { hasText, t } from '@/shared/i18n';
import { DisabledReason } from './DisabledReason';
import { DialogFooter, FormModal } from './FormModal';
import { useRestoreFocus } from './useRestoreFocus';

/**
 * Діалог, який збирає **обов'язкову причину** дії.
 *
 * ⛔ Причина потрібна не для протоколу. Відхилення без пояснення повертає
 * роботу тому, хто не знає, що виправляти (`ФВ-5.15`); повернення періоду без
 * причини через рік не пояснить, чому числа за закритий місяць змінилися
 * (`D-67`). Домен вимагає її сам і відмовляє `ECR-DOC-0422` — але дізнаватися
 * про обов'язкове поле з відмови сервера означає натиснути кнопку, зачекати і
 * прочитати червоне там, де достатньо було спитати.
 *
 * ⚠ Кнопка підтвердження **вимкнена**, доки поле порожнє: увімкнена кнопка,
 * яка гарантовано дасть 422, — це та сама обіцянка, якої система не виконує.
 *
 * ⚠ `minLength` (директива №15, §2, Шар 2) — та сама думка, доведена до
 * домену: «.» довжиною в один символ формально непорожня і так само нічого не
 * пояснює тому, хто читатиме її через рік. Поріг задає ВИКЛИКАЧ, бо він
 * залежить від дії: відхилення аркуша й повернення закритого періоду коштують
 * різного.
 */
export function ReasonModal({
  opened,
  title,
  label,
  description,
  confirmLabel,
  isPending,
  minLength,
  maxLength,
  returnFocusTo,
  children,
  onConfirm,
  onClose,
}: {
  opened: boolean;
  title: string;
  label: string;
  description?: string | undefined;
  confirmLabel: string;
  isPending?: boolean | undefined;

  /**
   * Скільки значущих символів потрібно, щоб кнопка ввімкнулася.
   *
   * ⚠ Без нього поріг — ОДИН символ, тобто дослівно чинна поведінка
   * («поле не порожнє»), а не нуль: нуль означав би увімкнену кнопку над
   * порожнім полем, що і є те `422`, заради якого діалог існує.
   */
  minLength?: number | undefined;

  /**
   * Скільки символів поле прийме щонайбільше (за замовчуванням - без межі).
   *
   * ⚠ Межа жорстка в самому полі, а не червоний текст після набору: сервер
   * відмовить `422` (`reasonTooLong`), і читати це з відмови - той самий
   * дефект, проти якого діалог існує. Рахується до `trim()`, тож
   * надіслане (після `trim()`) межу не перевищить.
   */
  maxLength?: number | undefined;

  /**
   * Куди повернути фокус, якщо елемент, що відкрив діалог, уже зник (пункт меню зникає разом із випадним списком):
   * зазвичай кнопка самого меню. Без нього - кнопка меню за `aria-labelledby`, далі заголовок сторінки.
   */
  returnFocusTo?: (() => HTMLElement | null) | undefined;

  /** Відомості над полем причини, які варто побачити до підтвердження (напр. наслідки дії). Підтвердження не блокують. */
  children?: ReactNode;
  onConfirm: (reason: string) => void;
  onClose: () => void;
}): JSX.Element {
  const [reason, setReason] = useState('');
  useRestoreFocus(opened, returnFocusTo);

  // ⛔ Рахуються символи ПІСЛЯ `trim()` — ті самі, що підуть на сервер
  // (`onConfirm(reason.trim())` нижче). Інакше поріг обходився б пробілами:
  // десять натискань на пробіл вмикали б кнопку, а домен отримував би
  // порожній рядок і відмовляв `ECR-DOC-0422` — тобто рівно те, чого діалог
  // мав не допустити.
  const required = Math.max(1, minLength ?? 1);
  const enough = reason.trim().length >= required;

  // ⚠ Поле очищається при КОЖНОМУ відкритті, а не при закритті. Причина
  // попередньої дії, що лишилася в полі, — найтихіший спосіб підписати
  // відхилення поясненням від зовсім іншого аркуша.
  useEffect(() => {
    if (opened) setReason('');
  }, [opened]);

  return (
    // ⛔ `returnFocus={false}`: фокус повертає `useRestoreFocus`. Власний `returnFocus` Mantine пізніше фокусував би
    // запам'ятований пункт меню, що за мить розмонтується, і крав би фокус у кнопки меню (гонка P3-F2).
    // ✎ G1: набрана причина — незбережене: `Esc`/фон питають «Відкинути зміни?»; `Ctrl+Enter` у полі — підтвердити.
    <FormModal opened={opened} onClose={onClose} title={title} returnFocus={false} dirty={reason.trim().length > 0}>
      {children}
      <Textarea
        label={label}
        description={description}
        value={reason}
        onChange={(event) => setReason(event.currentTarget.value)}
        maxLength={maxLength}
        minRows={3}
        autosize
        data-autofocus
      />

      <DialogFooter mt="md">
        <Button variant="default" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        {/* ✎ A-26 (тестер 06.12): вимкнена кнопка пояснює, ЧОМУ (бракує причини), а не мовчить. */}
        <DisabledReason reason={enough ? null : reasonNeeded(required)}>
          <Button
            disabled={!enough}
            data-dialog-primary
            loading={isPending === true}
            /*
             * ⛔ B145: закритий діалог не підтверджує. Після `opened = false` `Modal` ще ~200 мс лишається
             * в DOM (анімація закриття) з набраною причиною в полі, а власник дію вже завершив і зайнятість
             * зняв — клік по кнопці діалогу, що закривається, запускав дію ВДРУГЕ з тією самою причиною.
             */
            onClick={() => {
              if (opened) onConfirm(reason.trim());
            }}
          >
            {confirmLabel}
          </Button>
        </DisabledReason>
      </DialogFooter>
    </FormModal>
  );
}

/** Чому підтвердження ще вимкнене: бракує причини (з порогом, якщо він більший за один символ). */
function reasonNeeded(required: number): string {
  if (required <= 1) return hasText('dialog.reasonRequired') ? t('dialog.reasonRequired') : 'Enter a reason first.';

  return hasText('dialog.reasonMinLength')
    ? t('dialog.reasonMinLength', { min: required })
    : `Enter a reason of at least ${String(required)} characters.`;
}
