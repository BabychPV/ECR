import { cloneElement, useEffect, useId, useLayoutEffect, useRef, useState, type ComponentProps, type JSX, type ReactElement } from 'react';
import type { FloatingPosition } from '@mantine/core';
import type { Hint as HintComponent } from '@/shared/ui/Hint';
import { loadOnce, loadWithSecondTry } from '@/shared/ui/loadOnce';
import { preloadPart } from '@/shared/ui/partFailures';

/** Атрибут, за яким знаходимо тригер після заміни (див. `LazyHint`). */
const TriggerAttribute = 'data-lazy-hint';

const hint = loadOnce(async () => (await import('@/shared/ui/Hint')).Hint);

// Запит чанка стартує вже з імпортом модуля каркаса, а не з першого ефекту
// тригера: до першого кадру меню чанк зазвичай уже є, і підміна нікого не
// застає під фокусом.
preloadPart(hint.load);

function findTrigger(key: string): HTMLElement | undefined {
  return [...document.querySelectorAll<HTMLElement>(`[${TriggerAttribute}]`)].find(
    (element) => element.getAttribute(TriggerAttribute) === key,
  );
}

/**
 * `Hint` для каркаса (меню), підвантажений окремим чанком.
 *
 * ⛔ Не статичний імпорт: каркас — у графі КОЖНОГО маршруту, і підказка там
 * додавала ~0.8 КБ gzip до `DocumentPage`/`PeriodsPage` і 1.5 КБ до
 * `PipelinePage` (бюджет `D-132`). Поки чанк їде, тригер рендериться сам —
 * доступне ім'я в нього власне (`aria-label`), бракує лише видимої підказки.
 *
 * ⛔ Обгортати тригер ЗАВЖДИ, а не лише коли підказка потрібна (`disabled`
 * замість умовного рендера): інакше дерево між станами різне, тригер
 * перемонтовується, і фокус клавіатури падає на `body`. Заодно заміна
 * `fallback` на `Hint` стається одразу після першого кадру каркаса, а не
 * під фокусом людини, що вперше згортає меню.
 *
 * ⛔ Чанк `Hint` може дійти ПІСЛЯ того, як людина вже сфокусувала тригер і
 * натиснула Enter (повільний диск, холодний кеш): тоді `fallback` змінюється на
 * `Hint`, React бачить інший тип елемента на тому ж місці й створює тригер
 * ЗАНОВО — фокус падає на `body` (WCAG 2.4.3; e2e `navbarCollapse`, спорадично
 * при повільному чанку). Тому підміну робимо самі: у мить, коли чанк доїхав, і ДО
 * заміни, запам'ятовуємо, чи тригер у фокусі, а після неї повертаємо фокус на
 * новий вузол (знаходимо за `data-lazy-hint`).
 */
export function LazyHint({
  label,
  position,
  disabled = false,
  children,
}: {
  label: string;
  position: FloatingPosition;
  /** Див. `Hint.disabled`: розмітка та сама, підказки немає. */
  disabled?: boolean;
  children: ComponentProps<typeof HintComponent>['children'];
}): JSX.Element {
  const key = useId();
  const [Hint, setHint] = useState<typeof HintComponent | null>(() => hint.now());
  const restoreFocus = useRef(false);

  useEffect(() => {
    if (Hint !== null) return undefined;

    let live = true;
    void loadWithSecondTry(hint).then((loaded) => {
      if (!live || loaded === null) return;
      const active = document.activeElement;
      restoreFocus.current = active instanceof HTMLElement && active.getAttribute(TriggerAttribute) === key;
      setHint(() => loaded);
    });

    return () => {
      live = false;
    };
  }, [Hint, key]);

  useLayoutEffect(() => {
    if (!restoreFocus.current) return;
    restoreFocus.current = false;
    // Між доїздом чанка (де прапорець виставлено) і комітом заміни проходить кадр:
    // якщо за цей час фокус уже взяв інший елемент, назад його не віддаємо. Втрачений
    // через перемонтування тригера фокус завжди на `body` (або відсутній).
    const active = document.activeElement;
    if (active !== null && active !== document.body) return;
    findTrigger(key)?.focus({ preventScroll: true });
  }, [Hint, key]);

  const trigger = cloneElement(children as ReactElement<Record<string, unknown>>, {
    [TriggerAttribute]: key,
  }) as ComponentProps<typeof HintComponent>['children'];

  return Hint === null ? (
    trigger
  ) : (
    <Hint label={label} position={position} disabled={disabled}>
      {trigger}
    </Hint>
  );
}
