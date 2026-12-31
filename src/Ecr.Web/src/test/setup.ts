import { configure } from '@testing-library/react';
import { afterEach } from 'vitest';

/*
 * ⛔ Спільна межа асинхронних очікувань `waitFor`/`findBy*` — 5 с замість
 * типової 1 с. Під навантаженням повного прогону (vmThreads + паралельні
 * серверні набори) перехід модалки Mantine, перший рендер лінивого чанка чи
 * ланцюжок запитів перевищують секунду, і тести падали не через код
 * (`DocumentHeaderPanel`, `RegistryEntryEditor.reopenClearsForm`,
 * `TemplateVersionPage.round4`, 2026-09-25). Межа — лише верхня: умова, що
 * справджується швидко, так само швидко й проходить.
 */
configure({ asyncUtilTimeout: 5_000 });

/*
 * ⚠ jsdom не реалізує ані `matchMedia`, ані `ResizeObserver`, а Mantine і
 * RevoGrid звертаються до них при монтуванні. Без цих заглушок компонентний
 * тест падає не на своїй причині, а на відсутньому браузерному API — і
 * причину шукають у власному коді.
 */
if (typeof window !== 'undefined') {
  if (window.matchMedia === undefined) {
    Object.defineProperty(window, 'matchMedia', {
      /*
       * ⛔ `configurable: true` — НЕ косметика. Без нього властивість
       * невидалима, і `vi.stubGlobal('matchMedia', …)` падає з
       * `TypeError: Cannot redefine property: matchMedia`.
       *
       * ⚠ У пулі `forks`/`threads` це не проявлялося: там `globalThis` —
       * це глобал Node, куди vitest КОПІЮЄ ключі вікна jsdom (копії
       * налаштовні), тож `stubGlobal` редагував копію, а не цю властивість.
       * У `vmThreads` `globalThis` І Є вікном jsdom — тож stub б'ється
       * прямо сюди. Єдиний файл, який це ламало:
       * `src/app/__tests__/useRouteTransitionFocus.test.tsx`.
       *
       * ⚠ Заглушка від цього не слабшає: значення те саме, поведінка та
       * сама; змінюється лише те, чи можна її підмінити зверху — а
       * підміняти її тести й так уже мали право в чинному пулі.
       */
      configurable: true,
      writable: true,
      value: (query: string) => ({
        matches: false,
        media: query,
        onchange: null,
        addEventListener: () => {},
        removeEventListener: () => {},
        addListener: () => {},
        removeListener: () => {},
        dispatchEvent: () => false,
      }),
    });
  }

  if (globalThis.ResizeObserver === undefined) {
    globalThis.ResizeObserver = class {
      observe(): void {}
      unobserve(): void {}
      disconnect(): void {}
    } as unknown as typeof ResizeObserver;
  }

  // In Node a `BroadcastChannel` reaches every worker thread, so a sign-out for idleness in one test file signed out the page of another
  // one that ran at the same time. Each file is a browser of its own.
  const SharedChannel = globalThis.BroadcastChannel;
  if (SharedChannel !== undefined) {
    const browser = `${String(Math.random())}:`;
    globalThis.BroadcastChannel = class extends SharedChannel {
      constructor(name: string) {
        super(browser + name);
      }
    };
  }

  /*
   * ⛔ `IntersectionObserver` у jsdom НЕМАЄ зовсім, а `SheetTables.tsx` монтує
   * сітки документа саме за ним. Без заглушки кожен тест, що рендерить таблиці
   * аркуша, падав би на `ReferenceError`, тобто не на своїй причині.
   *
   * ⛔ Заглушка НАВМИСНО інертна: вона нікого не повідомляє про перетин
   * НІКОЛИ. Це не спрощення, а єдиний правдивий стан цього середовища — у
   * jsdom немає розкладки взагалі (`getBoundingClientRect` завжди нулі), тож
   * «що видно» тут не визначено, і будь-яка відповідь була б вигадкою.
   *
   * ⛔ І це саме та вигадка, якої не можна допускати ЗІ ЗНАКОМ «видно все»:
   * заглушка, що одразу рапортує перетин кожного спостережуваного вузла,
   * зробила б зеленим тест «сітки монтуються ліниво», довівши рівно
   * протилежне — що вони монтуються всі й одразу. Тест, якому потрібна ПОДІЯ
   * перетину, підміняє цей клас своїм (`vi.stubGlobal`) і сам вирішує, хто
   * саме з'явився, — див. `features/grid/__tests__/SheetTables.lazy.test.tsx`.
   */
  if (globalThis.IntersectionObserver === undefined) {
    globalThis.IntersectionObserver = class {
      readonly root = null;
      readonly rootMargin = '';
      readonly thresholds: readonly number[] = [];
      observe(): void {}
      unobserve(): void {}
      disconnect(): void {}
      takeRecords(): IntersectionObserverEntry[] {
        return [];
      }
    } as unknown as typeof IntersectionObserver;
  }

  /*
   * ⛔ `Q-299`: jsdom НЕ реалізує `Element.prototype.scrollIntoView` (немає
   * навіть заглушки, на відміну від `ResizeObserver`/`matchMedia` вище).
   * Mantine `Combobox` (усе, що на ньому стоїть — `Select`, `Autocomplete`,
   * …) викликає його з `setTimeout` під час навігації клавіатурою/кліком по
   * опції. Без полі-філу виклик кидає `TypeError:
   * items[index]?.scrollIntoView is not a function` АСИНХРОННО, поза
   * стеком самого тесту — тест міг щойно пройти («GREEN»), а виняток
   * усе одно валить весь воркер Vitest миттю пізніше
   * (`[vitest-pool]: Worker forks emitted error`), і наступний файл у тому ж
   * воркері отримує чужий крах. Симптом на позір — «клік підвисає
   * назавжди»: `userEvent.click` чекає мікрозадачі, які так і не
   * розв'язалися через мертвий воркер.
   */
  if (window.HTMLElement !== undefined && window.HTMLElement.prototype.scrollIntoView === undefined) {
    window.HTMLElement.prototype.scrollIntoView = function scrollIntoView(): void {};
  }

  /*
   * ⛔ `window.scrollTo` в jsdom Є, але не працює: він одразу віддає в
   * virtualConsole `Error: Not implemented: window.scrollTo`. Тому перевірка
   * `=== undefined`, як у заглушках вище, тут НЕ спрацювала б — саме тому
   * метод підмінюється беззастережно, а не за умовою.
   *
   * ⚠ Викликає його не наш код, а `react-router`: `RouterProvider` скидає
   * прокрутку на початок сторінки в layout-ефекті на кожну навігацію. Тобто
   * будь-який тест, що монтує реальний роутер (`AppLayout.prefetch`), друкує
   * у stderr чужу помилку зі стеком `react-dom` — і її читають як збій
   * власного коду, хоча тест міг падати зовсім з іншої причини.
   *
   * ⚠ Заглушка — саме порожня, а не «запам'ятай позицію»: у jsdom немає
   * розкладки, тож прокручувати нічого, і жодне місце в цьому коді не читає
   * `scrollX`/`scrollY`. Записувати позицію означало б завести неперевірений
   * код, що вдає браузерну поведінку, якої тут не існує.
   */
  window.scrollTo = function scrollTo(): void {};

  /*
   * ⛔ КОРІНЬ «повільного Mantine в jsdom». Один рендер випадного блоку
   * `Combobox` коштував ~35 СЕКУНД процесорного часу — і це не рендер, не
   * позиціювання і не обсяг даних, а взаємна рекурсія між jsdom і його
   * власним добирачем селекторів `nwsapi`.
   *
   * ⛔ Механізм, прочитаний у `nwsapi/src/nwsapi.js` і підтверджений
   * профілем. `nwsapi` не вміє станових псевдокласів (`:modal`,
   * `:fullscreen`, …) і питає про них «нативну» реалізацію:
   *
   *     isModal(node)      -> matchesNative(node, ':modal') || isFullscreen(node)
   *     isFullscreen(node) -> matchesNative(node, ':fullscreen') || …
   *     matchesNative      -> _matches || node.matches || …
   *
   * У браузері `node.matches` справді нативний. У jsdom `Element.matches`
   * реалізований ЧЕРЕЗ `nwsapi` — тобто `matchesNative` повертається туди,
   * звідки вийшов, і кожен рівень породжує наступні. Профіль однієї такої
   * перевірки: `:modal` — 56 632 виклики, `:fullscreen` — 82 349 579,
   * глибина вкладеності 2 910, 33.9 с ЧИСТОГО CPU (`cpuUsage`), із них уся
   * верхівка — `nwsapi.matches`/`Element.matches`. Жодного таймера,
   * `requestAnimationFrame` чи мікрозадачі при цьому не створюється, тому
   * ззовні це виглядає як «тест підвис».
   *
   * ⚠ Питає про це не наш код і не Mantine, а `tabbable` усередині пастки
   * фокуса: будь-який змонтований випадний блок/діалог перевіряє, чи він не
   * всередині модального вікна. Тому ціна виникала САМЕ тоді, коли Mantine
   * тримав випадний блок у DOM (`keepMounted`, дефолт `Combobox`) — і саме
   * це раніше сприйняли за «повільний рендер Mantine».
   *
   * ⚠ Відповідь `false` — не спрощення, а єдиний правдивий стан цього
   * середовища: у jsdom немає ні повноекранного режиму, ні модальних
   * діалогів (`showModal` не реалізовано), ні «картинка в картинці», ні
   * показаних popover. `nwsapi` дійшов би рівно до `false` — просто через
   * 82 мільйони викликів.
   *
   * ⚠ Селектор порівнюється ТОЧНО, а не «містить». `div, :modal` мусить
   * лишитися на розборі `nwsapi`: відповісти `false` за цілий складений
   * селектор було б неправильно. Точний збіг покриває всі виклики
   * `tabbable` і не бере на себе чужих рішень.
   *
   * ⚠ `:open`/`:closed` у списку не за виміром, а за читанням джерела:
   * `isOpen`/`isClosed` спершу перевіряють `details`/`dialog`, а для будь-
   * якого іншого елемента падають у той самий `matchesNative` — тобто в ту
   * саму рекурсію. Вони просто ще нікого тут не зачепили.
   */
  const DEAD_STATE_PSEUDO = new Set([
    ':fullscreen',
    ':modal',
    ':picture-in-picture',
    ':popover-open',
    ':open',
    ':closed',
  ]);

  const nwsapiMatches = window.Element.prototype.matches;

  window.Element.prototype.matches = function matches(this: Element, selectors: string): boolean {
    if (DEAD_STATE_PSEUDO.has(selectors)) {
      return false;
    }

    return nwsapiMatches.call(this, selectors);
  } as Element['matches'];
}

/*
 * F412: the word beside a number has its forms in the text itself, `{days|day|days}`. A person must never see that notation, so no test may
 * put it on the page: either the screen went past `t()`, or a copy of `t()` in the test does not know the forms (use `catalogText`).
 *
 * ⚠ The page is watched, not looked at in the end: hooks of the setup run last, when the test has already taken its page away.
 */
if (typeof MutationObserver !== 'undefined' && typeof document !== 'undefined') {
  let shown: string | null = null;
  const look = (records: readonly MutationRecord[]): void => {
    for (const record of records) {
      for (const node of record.type === 'characterData' ? [record.target] : record.addedNodes) {
        shown ??= /\{\w+\|[^{}]*\}/.exec(node.textContent ?? '')?.[0] ?? null;
      }
    }
  };
  const observer = new MutationObserver(look);
  observer.observe(document, { childList: true, characterData: true, subtree: true });
  afterEach(() => {
    look(observer.takeRecords());
    const raw = shown;
    shown = null;
    if (raw !== null) throw new Error(`The page shows the notation of the word forms: ${raw}`);
  });
}
