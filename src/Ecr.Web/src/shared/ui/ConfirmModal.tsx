import { useEffect, useState, type JSX, type ReactNode } from 'react';
import { Button, List, Stack, Text, TextInput } from '@mantine/core';
import { t } from '@/shared/i18n';
import { DialogFooter, FormModal } from './FormModal';
import { useRestoreFocus } from './useRestoreFocus';

/**
 * Підтвердження НЕЗВОРОТНОЇ дії (`KIT.md` §6.9 `ConfirmDialog`, правило `L6`).
 *
 * ⛔ Правило `L6` дослівно: «назва об'єкта в заголовку, дієслово на кнопці,
 * **фокус на Cancel**; тест: `document.activeElement` = Cancel».
 *
 * ⚠ Фокус на БЕЗПЕЧНІЙ дії — не дрібниця смаку. Діалог, у якому `Enter`
 * одразу виконує незворотне, гірший за відсутність діалогу: він створює
 * відчуття захисту, якого немає. Людина, що звикла підтверджувати
 * «Enter'ом», видалить роль, закриє період і опублікує версію, жодного разу
 * не прочитавши, ЩО саме вона підтверджує.
 *
 * ⛔ Сьогодні підтвердження збирають руками на сторінках
 * (`PeriodsPage.tsx` — архівація, `MethodologyVersionsPage.tsx` — видалення
 * формули): `<Modal>` + `<Text>` + `<Group>` із двома кнопками, БЕЗ
 * `data-autofocus`. У такій формі пастка фокуса Mantine бере перший
 * фокусований вузол у DOM — а це хрестик у шапці діалогу, а не «Скасувати».
 * Тобто захист, який правило `L6` описує, там просто не реалізований, і
 * жоден тест цього не ловив. Саме цю форму компонент і замінює.
 */
interface ConfirmConsequence {
  readonly text: string;

  /**
   * ⚠ «Примітка» — не наслідок, а уточнення (бляклим). Наслідки й примітки
   * розділені навмисно: список, де все однаково жирне, читають по діагоналі.
   */
  readonly note?: boolean | undefined;
}

interface TypeToConfirm {
  /** Рядок, який треба ввести дослівно (зазвичай — назва об'єкта). */
  readonly value: string;

  /**
   * ⛔ Підпис поля ОБОВ'ЯЗКОВИЙ, і тому це об'єкт, а не окремий проп-рядок:
   * поле без `label` — порушення `ФВ-14.20`, яке зупиняє лінтер. Placeholder
   * не рахується: він зникає при першому ж символі.
   */
  readonly label: string;
}

interface ConfirmModalProps {
  readonly opened: boolean;

  /** ⚠ Із НАЗВОЮ ОБ'ЄКТА: «Delete role “Night shift”?», не «Are you sure?». */
  readonly title: string;

  readonly text?: ReactNode | undefined;
  readonly consequences?: readonly (string | ConfirmConsequence)[] | undefined;

  /** ⚠ ДІЄСЛОВО на кнопці підтвердження: «Delete role», не «OK». */
  readonly verb: string;

  /** ⚠ За замовчуванням — чинний ключ каталогу `common.cancel`. */
  readonly cancelLabel?: string | undefined;

  /** ⚠ За замовчуванням `true`: цей діалог існує саме для незворотного. */
  readonly danger?: boolean | undefined;

  readonly typeToConfirm?: TypeToConfirm | undefined;

  /**
   * Зовнішня причина, з якої підтверджувати НЕМА СЕНСУ.
   *
   * ⚠ Проп існує тому, що так уже зроблено на місці: `PeriodsPage.tsx`
   * блокує архівацію, доки є відкриті періоди, — сервер однаково відмовить
   * `409 ECR-PRD-0409`, і підтвердження, заздалегідь приречене на відмову,
   * гірше за недоступну кнопку. Без цього пропа компонент не замінив би
   * чинний діалог, а став би другим поруч.
   */
  readonly confirmDisabled?: boolean | undefined;

  readonly isPending?: boolean | undefined;

  /** Куди повернути фокус, якщо елемент, що відкрив діалог (пункт меню), уже зник; див. `useRestoreFocus`. */
  readonly returnFocusTo?: (() => HTMLElement | null) | undefined;
  readonly onConfirm: () => void;
  readonly onClose: () => void;

  /**
   * Довільний БЛОК між наслідками й кнопками — те, що не є реченням.
   *
   * ⚠ Додано для X-23 (четвертий раунд UX): діалог видалення одиниці й запису
   * довідника показує стан перевірки «де використано» — скелет, перелік
   * залежних із бейджами виду, відмову. `text` для цього не годиться: він
   * лягає в `<Text>` (тобто `<p>`), а блок усередині абзацу — недійсна
   * розмітка (R-20). Існуючі виклики нічого не передають і не змінюються.
   */
  readonly children?: ReactNode | undefined;
}

function asConsequence(item: string | ConfirmConsequence): ConfirmConsequence {
  return typeof item === 'string' ? { text: item } : item;
}

export function ConfirmModal({
  opened,
  title,
  text,
  consequences,
  verb,
  cancelLabel,
  danger = true,
  typeToConfirm,
  confirmDisabled,
  isPending,
  returnFocusTo,
  onConfirm,
  onClose,
  children,
}: ConfirmModalProps): JSX.Element {
  const [typed, setTyped] = useState('');
  useRestoreFocus(opened, returnFocusTo);

  /*
   * ⚠ Поле очищається при КОЖНОМУ відкритті — той самий аргумент, що і в
   * `ReasonModal`: назва об'єкта, набрана для ПОПЕРЕДНЬОГО видалення, робить
   * кнопку наступного видалення активною ще до того, як людина прочитала
   * заголовок.
   */
  useEffect(() => {
    if (opened) setTyped('');
  }, [opened]);

  const cancel = cancelLabel ?? t('common.cancel');
  const items = consequences ?? [];
  const hasText = text !== undefined && text !== null && text !== '' && text !== false;

  // Порівняння ДОСЛІВНЕ (з точністю до країв рядка): у цьому й сенс поля —
  // змусити прочитати назву, а не натиснути «так».
  const typeBlocked = typeToConfirm !== undefined && typed.trim() !== typeToConfirm.value;

  return (
    <FormModal
      opened={opened}
      onClose={onClose}
      title={title}
      // ✎ G1: підтвердження власних даних не має — закриття без «Відкинути зміни?»; Enter у полі «введіть назву»
      // небезпечну дію не натискає (dialogEnter.ts), фокус і далі на «Cancel» (L6).
      guard={false}
      // ⛔ Фокус повертає `useRestoreFocus` (власний `returnFocus` Mantine крав би його в кнопки меню, гонка P3-F2).
      returnFocus={false}
      /*
       * ⚠ Хрестик СВІДОМО лишається з власним ім'ям Mantine («Close»), а не
       * отримує підпис «Скасувати». Дві кнопки з однаковим іменем у тому
       * самому діалозі читалка оголошує однаково, і перелік елементів
       * перестає їх розрізняти. Тут, на відміну від `DetailDrawer`, хрестик
       * не єдиний спосіб вийти: поруч стоїть названа кнопка скасування, на
       * якій і стоїть фокус.
       */
    >
      <Stack gap="sm">
        {hasText ? <Text size="sm">{text}</Text> : null}

        {/*
         * ⛔ `D15-06`: порожній `consequences[]` НЕ дає порожнього списку.
         * `<List>` без елементів — це відступ і маркер порожнечі там, де
         * читач очікує змісту.
         */}
        {items.length > 0 ? (
          <List
            size="sm"
            spacing="xs"
            data-testid="confirm-consequences"
            /*
             * ✎ DOCUX (огляд UI 27.11, «Delete document…»): маркер Mantine стоїть ВСЕРЕДИНІ рядка (`list-style-position: inside`),
             * а обгортка пункту (`inline-flex`) займає всю ширину — довгий пункт виходив за діалог на ширину маркера, і в
             * діалозі з'являлась горизонтальна прокрутка. Маркер — у відступі зліва, текст переноситься.
             */
            styles={{ root: { listStylePosition: 'outside', paddingInlineStart: 'var(--mantine-spacing-md)' } }}
          >
            {items.map((item) => {
              const consequence = asConsequence(item);

              return (
                <List.Item key={consequence.text}>
                  <Text size="sm" {...(consequence.note === true ? { c: 'dimmed' } : {})}>
                    {consequence.text}
                  </Text>
                </List.Item>
              );
            })}
          </List>
        ) : null}

        {children !== undefined && children !== null ? <div data-testid="confirm-body">{children}</div> : null}

        {typeToConfirm !== undefined ? (
          <TextInput
            label={typeToConfirm.label}
            value={typed}
            onChange={(event) => setTyped(event.currentTarget.value)}
            data-testid="confirm-type-to-confirm"
          />
        ) : null}

        <DialogFooter>
          {/*
           * ⛔ `data-autofocus` стоїть тут і ТІЛЬКИ тут. Пастка фокуса Mantine
           * (`@mantine/hooks/use-focus-trap`) шукає `[data-autofocus]` першим;
           * не знайшовши — бере перший фокусований вузол, тобто хрестик у
           * шапці. Перенести атрибут на кнопку підтвердження = зробити
           * `Enter` виконавцем незворотної дії.
           */}
          <Button variant="default" data-autofocus onClick={onClose} data-testid="confirm-cancel">
            {cancel}
          </Button>

          <Button
            {...(danger ? { color: 'statusError' } : {})}
            loading={isPending === true}
            disabled={typeBlocked || confirmDisabled === true}
            /*
             * ⛔ B145: закритий діалог не підтверджує. Після `opened = false` `Modal` ще ~200 мс
             * лишається в DOM (анімація закриття), а власник у цю мить дію вже завершив і зайнятість
             * зняв — клік по кнопці діалогу, що закривається, запускав дію ВДРУГЕ (другий DELETE/POST
             * без підтвердження). Умова тут, а не у власниках: відкритість знає сам діалог.
             */
            onClick={() => {
              if (opened) onConfirm();
            }}
            data-testid="confirm-verb"
          >
            {verb}
          </Button>
        </DialogFooter>
      </Stack>
    </FormModal>
  );
}
