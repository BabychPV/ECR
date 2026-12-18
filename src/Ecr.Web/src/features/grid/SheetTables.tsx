import { clearNeedsInput, publishNeedsInput, publishUnmountedTables } from './needsInputStore';
import { documentRequiredInputsKey, getDocumentRequiredInputs, getRequiredInputs, requiredInputsKey, seedRequiredInputs } from './requiredInputsServer';
import { QueryClientContext, useQueries, useQuery, useQueryClient } from '@tanstack/react-query';
import { useCallback, useContext, useEffect, useRef, useState, type JSX, type ReactNode, type RefObject } from 'react';
import { GridHeight, useGridFitHeight } from './gridFitHeight';
import { Box, Button, Group, Skeleton, Stack, Text } from '@mantine/core';
import type { DocumentTableDto } from '@/api/types';
import { focusSoon } from '@/shared/a11y/focus';
import { localized } from '@/shared/i18n/localized';
import { TableChatBadge } from '@/features/tableChat/TableChatBadge';
import { t } from '@/shared/i18n';
import { DocumentGrid } from './DocumentGrid';
import { tableNumber } from './tableTreeModel';
import { completeCellNavigation, useCellNavigation } from './cellNavigation';

/**
 * Усі таблиці активного аркуша — ОДНИМ лінивим елементом, сітки монтуються
 * за прокруткою.
 *
 * ⛔ Цей модуль існує заради однієї межі: усе, що тягне ядро `RevoGrid`,
 * лежить ЗА виразом `import()` у `DocumentPage.tsx` — отже в окремому чанку,
 * — але потрапляє в дерево React ЗВИЧАЙНИМ рендером, без `React.lazy` і без
 * `<Suspense>`. Обидві половини цього речення куплені вимірюванням, не
 * смаком.
 *
 * ⛔ ЩО ЛАМАЛОСЯ (#295). `DocumentPage` малював `<Suspense>`, а всередині —
 * `active.tables.map(...)` з ЛІНИВИМ `DocumentGrid`. На документі чинного
 * розміру (91 таблиця на аркуші — `Ecr.DataGen/DistributionProfile.cs`:
 * `TablesPerDocument = 90` плюс контрольна таблиця гейта; числа зняті з
 * чинного `.xlsm`, `docs/01-as-is-overview.md`) сітка не з'являлася НІКОЛИ.
 * Замір на стенді (`tools/e2e-stand.ps1`, той самий документ, зрізали
 * кількість таблиць):
 *
 *   1 таблиця  → сітка за 3 с     6 таблиць  → не з'явилася (60 с очікування)
 *   4 таблиці  → сітка за 3 с     7, 8, 10   → не з'явилася
 *   5 таблиць  → сітка за 6–13 с  30, 91     → не з'явилася
 *
 * ⛔ ЩО ВИННЕ — і що НЕ винне. Перебрано по черзі, кожне окремим прогоном:
 *   — не «важка» таблиця: шоста ПООДИНЦІ малюється за 3 с, а будь-які шість
 *     поспіль (`tables[6,12)`, `tables[10,16)`) — ні;
 *   — не кількість МЕЖ: `<Suspense>` на кожну таблицю (91 межа) поводиться
 *     так само;
 *   — не `useQueries` довідників: прибраний цілком — цикл лишився;
 *   — не `StrictMode` (`main.tsx`): знятий — цикл лишився;
 *   — не колонка підпису рядка (`__rowLabel`, #280): сітки з нею малюються
 *     за 3 с, щойно кількість таблиць нижча за межу.
 * Винне поєднання `lazy`/`<Suspense>` із великою кількістю компонентів під
 * межею. Статичний імпорт тих самих 91 сітки — 4 с; `import()` у стан через
 * ефект — 5 с; `lazy` з ОДНИМ елементом `SheetTables`, усередині якого ті
 * самі 91 сітка, — знову ніколи.
 *
 * ⛔ ЩО ДОДАЄ ЦЯ ВЕРСІЯ і чому цього не досить було зробити в #295. Той
 * пакет прибрав межу очікування — сітки з'явилися, усі 91 за 4–5 с. Але
 * малювати 91 сітку й робити 91 запит зрізу заради екрана, на якому видно
 * одну-дві таблиці, — марна робота, і платить за неї не лише браузер:
 * `GET /documents/{id}/tables/{id}` — найважчий регулярний запит системи
 * (бюджет p95 1.5 с на 500×60, `GetTableSliceHandler`). Тому `DocumentGrid`
 * монтується лише для таблиці, що потрапила у видиму область (або близько
 * до неї), — і лишається змонтованим назавжди.
 *
 * ⛔ РОЗМОНТОВУВАТИ ПРИ ПРОКРУТЦІ ГЕТЬ — НЕ МОЖНА, і це не питання швидкості.
 * У `DocumentGrid` живе стан, якого немає більше ніде: незбережені правки
 * (`pending`), підтверджені значення (`overrides`), історія Undo/Redo
 * (`UndoStack`, ≥50 кроків — вимога `B21` §12), виділення, ширини колонок.
 * Розмонтування викинуло б усе це мовчки, а повернення прокрутки назад
 * коштувало б ще одного запиту зрізу.
 *
 * ⛔ ВИСОТА ЗАГЛУШКИ — не косметика, а умова, без якої весь механізм
 * безглуздий. Заглушка нульової (чи довільно малої) висоти означає, що всі
 * 91 слот схлопуються в один екран, `IntersectionObserver` бачить їх усі
 * одразу — і монтується знову все. Тому слот кожної таблиці — і порожній, і
 * зайнятий — тримає `minHeight` (`TableSlotMinHeight`), узгоджений із
 * висотою самої сітки (`DocumentGrid`: `style={{ height: '70vh' }}`).
 *
 * ⚠ `minHeight` стоїть на слоті ЗАВЖДИ, а не лише на заглушці, і це теж
 * куплено міркуванням про каскад: щойно змонтована сітка ще не має зрізу і
 * малює власний скелет (`AsyncBoundary`, `skeleton="table"`, ~250 px). Якби
 * слот у цей момент стискався з 70vh до 250 px, розмітка підтягла б наступні
 * таблиці у видиму область — і монтування пішло б ланцюгом, тобто рівно
 * тим, чого ця картка уникає.
 *
 * ⚠ Заголовок таблиці видимий ОДРАЗУ для ВСІХ таблиць, змонтованих і ні:
 * інакше прокрутка сторінкою заглушок не має сенсу — людина не знає, повз що
 * вона їде. Той самий заголовок малює й `DocumentPage` у стані «чанк сітки
 * ще вантажиться», тож розмітка не стрибає між цими двома станами.
 *
 * ⚠ Бюджет збережено, і саме тому тут новий модуль, а не статичний імпорт у
 * `DocumentPage`: `RevoGrid` — 79,1 % джерел чанка сторінки, через нього
 * маршрут важив 259,2 КБ при межі 250 (`D-132`). Vite ріже чанк за виразом
 * `import()`, а не за тим, `lazy` його обгортає чи `then`, — тож розбиття
 * лишилося те саме.
 */
export interface SheetTablesProps {
  readonly documentId: number;
  readonly periodKey: number;
  /** Останній день періоду (`PeriodDto.periodEnd`) — `asOf` Lookup-пікерів сітки (D1-02); `null` — ще невідомий. */
  readonly periodEnd?: string | null;
  readonly readOnly: boolean;
  /**
   * ✎ D-442: стан аркуша (`Draft`/`Submitted`/`Approved`/…) — сітка бере з нього лише ВИГЛЯД (затверджений —
   * без штриховки) і склад рядків (поданий/затверджений — без додавання й видалення рядків).
   */
  readonly sheetState?: string | undefined;
  readonly tables: readonly DocumentTableDto[];
  /**
   * `stack` — усі таблиці аркуша стосом із лінивим монтуванням (як до `UI-22`);
   * `single` — на екрані лише вибрана таблиця (макет `docs/design/hybrid`, екран документа).
   *
   * ⛔ У `single` сітки, які вже змонтовані, НЕ розмонтовуються при перемиканні таблиці, а
   * лише ховаються: у них живуть незбережені правки й Undo (коментар компонента вище).
   */
  readonly layout?: 'stack' | 'single';
  /** Вибрана таблиця для `single`. */
  readonly selectedTableInstanceId?: number | undefined;
  /** Перехід від зауваження вимагає іншу таблицю (`single`, `ФВ-5.6`). */
  readonly onSelectTable?: (tableInstanceId: number) => void;
  /** Що стоїть перед заголовком вибраної таблиці (`single`): перемикач дерева таблиць. */
  readonly titleStart?: ReactNode;
  /** Що стоїть праворуч у рядку заголовка (`single`): підказка клавіш (`UI-41`). */
  readonly titleEnd?: ReactNode;
  /** ✎ ui-sheet-focus: таблиця «на весь екран» — слот без зарезервованої висоти `TableSlotMinHeight`. */
  readonly fullScreen?: boolean;
  /** ✎ fx-b82-ui-meds: предок і слотів, і дерева таблиць — на ньому `--ecr-grid-h`, щоб дерево (липка колонка) теж не тягнуло сторінку. */
  readonly fitHost?: RefObject<HTMLElement | null>;
}

/**
 * Атрибут слота таблиці: несе `tableInstanceId`.
 *
 * ⚠ Ідентифікатор читається З DOM, а не із замикання, бо спостерігач
 * повідомляє про ЕЛЕМЕНТ. Тримати окрему мапу «вузол → id» означало б завести
 * друге джерело тієї самої відповідності й стежити за його узгодженістю при
 * кожній зміні переліку таблиць.
 */
export const TableSlotAttribute = 'data-table-slot';

/**
 * Зарезервована висота слота таблиці.
 *
 * ⛔ `70vh` — та сама висота, що й у самої сітки (`DocumentGrid`:
 * `style={{ height: '70vh' }}`). Розійшовшись із нею, значення зіпсує рівно
 * те, заради чого існує: менше — і в екран влізе більше слотів, ніж таблиць
 * поміщається насправді; більше — і між таблицями з'явиться порожнеча.
 *
 * ⛔ А `+ 160px` (✎ doc-header-1366-2: +32 px - друга зарезервована смуга панелі таблиці на 1181-1500 px, `gridToolbar.css`; було 128) — це рівно те, що змонтована сітка має ПОНАД саму сітку:
 * заголовок таблиці, панель Undo/Redo/Зберегти, рядок стану під панеллю
 * (`.ecr-grid-statusline`, AC-5: +32 px проти 96) і проміжки `gap="xs"`.
 * Без цього доданку слот РОСТЕ в мить, коли приходить зріз, — і сторінка
 * їде під руками.
 *
 * ⛔ Ціна цієї дрібниці вже сплачена один раз: `e2e/keyboardPath.spec.ts`
 * («від входу до виходу самою лише клавіатурою») почервонів саме через неї.
 * Прохід міряє кільце фокуса ПІКСЕЛЯМИ: читає прямокутник кнопки
 * «Перевірити», знімає область навколо нього без фокуса, фокусує і знімає
 * ще раз (`e2e/focus.ts`). Доки слоти росли, сторінка встигала зсунутися
 * МІЖ цими двома знімками — обрізка переставала накривати кнопку і
 * накривала нерухому шапку, обидва знімки виходили однакові, і вимір давав
 * «кільце фокуса невидиме — різниця 0.00 %». Тобто зламана перевірка
 * вказувала не туди: кільце було на місці, їхала сторінка.
 *
 * ⚠ Постійна висота слота — не косметика й не «догодити прогону»: сторінка,
 * яка стрибає під час завантаження, однаково промахує повз кнопку і в руках
 * людини. Тримає це число `e2e/lazyTables.spec.ts` — він порівнює висоту
 * порожнього слота з висотою змонтованого і падає, щойно вони розійшлися.
 */
export const TableSlotMinHeight = `calc(${GridHeight} + 160px)`;

/**
 * Наскільки раніше за появу в екрані монтувати сітку.
 *
 * ⚠ Не нуль: зріз таблиці приходить не миттєво (бюджет p95 1.5 с), і
 * монтування рівно в мить появи означало б, що людина завжди бачить спершу
 * скелет. Запас у 200 px — приблизно третина екрана — дає сітці почати
 * запит, доки слот ще під згином.
 */
export const MountAheadMargin = '200px 0px';

export function SheetTables({
  documentId,
  periodKey,
  periodEnd = null,
  readOnly,
  sheetState,
  tables,
  layout = 'stack',
  selectedTableInstanceId,
  onSelectTable,
  titleStart,
  titleEnd,
  fullScreen = false,
  fitHost,
}: SheetTablesProps): JSX.Element {
  const single = layout === 'single';

  /**
   * Екземпляри таблиць, чиї сітки вже змонтовані.
   *
   * ⚠ У межах аркуша множина тільки РОСТЕ — див. заборону розмонтовувати в
   * коментарі компонента.
   *
   * ⛔ C1-01: але id, яких на аркуші/періоді вже НЕМАЄ, з неї прибираються
   * (ефект нижче). Їхні сітки вже розмонтовані перемиканням аркуша (правки
   * живуть у `pendingStore`, Undo пропало разом із сіткою), а лишені в множині
   * id при поверненні на аркуш монтували ВСІ колись відвідані сітки одним
   * комітом — і кожна йшла по свій зріз.
   */
  const [mounted, setMounted] = useState<ReadonlySet<number>>(() => new Set<number>());
  // ✎ DOCUX L6-клієнт: переліки обов'язкових входів сервера — окремим вузлом (без клієнта запитів — тест, інший екран — немає).
  const hasQueryClient = useContext(QueryClientContext) !== undefined;

  useEffect(() => {
    const present = new Set(tables.map((table) => table.tableInstanceId));

    setMounted((previous) => {
      let gone = false;
      for (const id of previous) {
        if (!present.has(id)) {
          gone = true;
          break;
        }
      }

      return gone ? new Set([...previous].filter((id) => present.has(id))) : previous;
    });
  }, [tables]);

  /** Вузли слотів; заповнює React під час фіксації, ДО ефекту нижче. */
  const slots = useRef(new Map<number, HTMLDivElement>());
  // ✎ doc-head-a2: сітка вміщується у вікно під шапкою (`gridFitHeight.ts`) — «Go to» не рухає сторінку, а ціль видно.
  const firstSlot = useCallback((): HTMLElement | null => {
    const first = tables.find((table) => slots.current.has(table.tableInstanceId));

    return first === undefined ? null : (slots.current.get(first.tableInstanceId) ?? null);
  }, [tables]);
  useGridFitHeight(firstSlot, !fullScreen, fitHost);

  // ⛔ T3-10: ліниві таблиці були недосяжні клавіатурою — у заглушці не було фокусованого елемента,
  // тож Tab проходив повз 90 слотів, і таблицю мав «відкрити» лише скрол. Тепер у заглушці є кнопка
  // «Load now»: Tab (або Enter) монтує сітку, а фокус, який мала зникла заглушка, переходить на
  // заголовок таблиці. Рішення дизайну: кнопка, а не Tab-стоп на самому слоті/PageDown-хак.
  const focusedPlaceholder = useRef<number | null>(null);

  const mountNow = (id: number): void => {
    setMounted((previous) => (previous.has(id) ? previous : new Set(previous).add(id)));
  };

  useEffect(() => {
    const id = focusedPlaceholder.current;
    if (id === null || !mounted.has(id)) return;

    focusedPlaceholder.current = null;
    focusSoon(slots.current.get(id)?.querySelector<HTMLElement>('[data-table-title]'), true);
  }, [mounted]);

  /**
   * Які слоти спостерігати. `single`: лише вибраний, ще не змонтований, — він єдиний видимий, і
   * спостерігач змонтує його в першому ж такті (у браузері слот у полі зору одразу).
   *
   * ⚠ Монтування й тут — через спостерігача, а не безумовне: «сітка — лише для того, що видно»
   * лишається однією обіцянкою для обох режимів (і `renderFeedback.test.tsx` її тримає).
   */
  useEffect(() => {
    const candidates = single
      ? tables.filter((table) => table.tableInstanceId === selectedTableInstanceId)
      : tables;

    /*
     * ⚠ Немає `IntersectionObserver` (дуже старий браузер) — монтуємо все, як
     * робив #295. Це свідома деградація до ПОПЕРЕДНЬОЇ, робочої поведінки, а
     * не до порожнього екрана: сторінка лишається придатною, просто дорогою.
     */
    if (typeof IntersectionObserver === 'undefined') {
      if (candidates.some((table) => !mounted.has(table.tableInstanceId))) {
        setMounted((previous) => {
          const next = new Set(previous);
          for (const table of candidates) next.add(table.tableInstanceId);
          return next;
        });
      }

      return;
    }

    const observer = new IntersectionObserver(
      (entries) => {
        const appeared: number[] = [];

        for (const entry of entries) {
          if (!entry.isIntersecting) continue;

          const raw = entry.target.getAttribute(TableSlotAttribute);
          if (raw !== null) appeared.push(Number(raw));
        }

        if (appeared.length === 0) return;

        setMounted((previous) => {
          const next = new Set(previous);
          for (const id of appeared) next.add(id);

          // ⚠ Та сама множина, якщо нічого не додалося: інакше кожне
          // спрацювання спостерігача давало б новий `Set`, новий рендер і —
          // через залежність ефекту нижче — нового спостерігача. Цикл без
          // кінця і без жодної видимої причини.
          return next.size === previous.size ? previous : next;
        });
      },
      { rootMargin: MountAheadMargin },
    );

    /*
     * ⚠ Спостерігач створюється НАНОВО на кожну зміну `mounted` — і це не
     * марнотратство, а те, що робить механізм самовідновним. Монтування
     * змінює розмітку (скелет сітки нижчий за заглушку рівно доти, доки не
     * прийшов зріз); новий спостерігач при першому ж такті повідомляє про
     * ПОТОЧНИЙ перетин усіх слотів, що лишилися, — тобто сам добирає ті, які
     * доїхали у видиму область через цей зсув. Старий, створений до зсуву,
     * мовчав би про них до наступної прокрутки.
     */
    for (const table of candidates) {
      if (mounted.has(table.tableInstanceId)) continue;

      const node = slots.current.get(table.tableInstanceId);
      if (node !== undefined) observer.observe(node);
    }

    return () => observer.disconnect();

    /*
     * ⚠ `tables` тут мусить бути СТАБІЛЬНИМ між рендерами сторінки — інакше
     * ефект перезапускається на кожен її рендер, а перше повідомлення
     * спостерігача асинхронне, і черга «створили → знищили → створили» може
     * не доставити його жодного разу. Тому `DocumentPage` мемоізує групування
     * аркушів (`useMemo(groupBySheet…)`), і це не косметика там теж.
     */
  }, [tables, mounted, single, selectedTableInstanceId]);

  /**
   * Перехід від зауваження до комірки (`ФВ-5.6`, `cellNavigation.ts`).
   *
   * ⚠ Ціль — ПЕРШИЙ екземпляр таблиці з потрібним `tableDefId` на активному
   * аркуші: зауваження сервера адресоване описом таблиці, не екземпляром.
   * Таблиці на аркуші немає — запит чекає: сторінка саме перемикає аркуш, і
   * нові `tables` прийдуть наступним рендером.
   */
  const navigation = useCellNavigation();
  const navigationTarget =
    navigation === null
      ? undefined
      : tables.find((table) =>
          navigation.tableInstanceId === undefined
            ? table.tableDefId === navigation.tableDefId
            : table.tableInstanceId === navigation.tableInstanceId,
        );

  /** Запит, до слота якого вже прокрутили: прокрутка — одна на клік. */
  const scrolledFor = useRef<number | null>(null);

  useEffect(() => {
    if (navigation === null || navigationTarget === undefined) return;

    const id = navigationTarget.tableInstanceId;

    // ⚠ `single`: зауваження в іншій таблиці — спершу вибрати її, інакше слот прихований і
    // прокручувати нема до чого.
    if (single && id !== selectedTableInstanceId) onSelectTable?.(id);

    // ⛔ Сітка цільової таблиці може бути ще не змонтована (далеко внизу
    // аркуша): спостерігач змонтує її лише після прокрутки, а плавна
    // прокрутка сторінки проходить повз 90 заглушок не миттєво. Тому монтуємо
    // явно, не чекаючи спостерігача.
    if (!mounted.has(id)) {
      setMounted((previous) => (previous.has(id) ? previous : new Set(previous).add(id)));
    }

    if (scrolledFor.current !== navigation.seq) {
      scrolledFor.current = navigation.seq;
      const slot = slots.current.get(id);
      // ✎ fx-live-b70-meds AC-2: «Go to» з Issues (`keepPage`) не крутить сторінку до верху таблиці, якщо її слот уже
      // у вікні (+163…251 px на live): сітка сама прокручується до комірки. Слот за межею вікна — як доти.
      const inView = navigation.keepPage === true && slot !== undefined && slot.getBoundingClientRect().top < window.innerHeight;
      if (!inView) slot?.scrollIntoView?.({ block: 'start', behavior: 'smooth' });
    }

    // Зауваження до таблиці цілком: слот у полі зору — перехід завершено.
    // Решту завершить сітка, коли поставить фокус на комірку.
    if (navigation.rowKey === null) completeCellNavigation(navigation.seq);
  }, [navigation, navigationTarget, mounted, single, selectedTableInstanceId, onSelectTable]);

  return (
    <>
      {hasQueryClient && <RequiredInputsPublisher documentId={documentId} periodKey={periodKey} tables={tables} mounted={mounted} />}
      {tables.map((table) => {
        const id = table.tableInstanceId;
        const isMounted = mounted.has(id);
        const isSelected = id === selectedTableInstanceId;

        // ⚠ `single`: невибрана й незмонтована таблиця слота не має зовсім — у DOM рівно
        // одна видима таблиця плюс приховані змонтовані.
        if (single && !isSelected && !isMounted) return null;
        const navigateTo =
          navigation !== null && navigation.rowKey !== null && navigationTarget === table
            ? navigation
            : null;

        return (
          <Stack
            key={id}
            gap="xs"
            ref={(node: HTMLDivElement | null) => {
              if (node === null) slots.current.delete(id);
              else slots.current.set(id, node);
            }}
            data-table-slot={id}
            data-table-mounted={isMounted}
            data-table-selected={single ? isSelected : undefined}
            // ⛔ Саме інлайновий `minHeight`, а не `mih` Mantine: значення —
            // умова роботи механізму (коментар компонента), і воно має бути
            // видимим і перевірюваним рівно там, де записане.
            // ⛔ `single`: прихована сітка — `display: none`, а не розмонтування (правки, Undo).
            style={{
              minHeight: fullScreen ? 0 : TableSlotMinHeight,
              display: single && !isSelected ? 'none' : undefined,
            }}
          >
            {single ? (
              // Макет: `.tablebar` — перемикач дерева, номер і назва таблиці (`h2`).
              <Group gap="xs" wrap="nowrap" mih={28}>
                {titleStart}
                <Text component="h2" size="md" fw={600} data-table-title tabIndex={-1} truncate>
                  <Text span ff="monospace" size="xs" c="dimmed" mr="xs">
                    {tableNumber(table, tables)}
                  </Text>
                  {localized(table.tableNameL10n)}
                </Text>
                {/* ✎ TC: чат таблиці - лічильник «повідомлень · нових» у назві (читає те, що опублікувала кнопка шапки). */}
                <TableChatBadge documentId={documentId} tableCode={table.tableCode} sheetCopyId={table.sheetCopyId ?? null} sheetCode={table.sheetCode} />
                {titleEnd}
              </Group>
            ) : (
              /* `tabIndex={-1}`: сюди повертається фокус, коли заглушка, що його мала, замінюється сіткою. */
              <Group gap="xs" wrap="nowrap">
                <Text fw={600} data-table-title tabIndex={-1}>
                  {localized(table.tableNameL10n)}
                </Text>
                <TableChatBadge documentId={documentId} tableCode={table.tableCode} sheetCopyId={table.sheetCopyId ?? null} sheetCode={table.sheetCode} />
              </Group>
            )}

            {isMounted ? (
              <DocumentGrid
                documentId={documentId}
                tableInstanceId={id}
                tableDefId={table.tableDefId}
                sheetDefId={table.sheetDefId}
                sheetCopyId={table.sheetCopyId ?? null}
                sheetCode={table.sheetCode}
                tableCode={table.tableCode}
                periodKey={periodKey}
                periodEnd={periodEnd}
                readOnly={readOnly}
                sheetState={sheetState}
                allowsDynamicRows={table.allowsDynamicRows}
                maxDynamicRows={table.maxDynamicRows}
                navigateTo={navigateTo}
                hidden={single && !isSelected}
              />
            ) : (
              <LazyTablePlaceholder
                onFocus={() => {
                  focusedPlaceholder.current = id;
                }}
                onLoad={() => {
                  focusedPlaceholder.current = id;
                  mountNow(id);
                }}
              />
            )}
          </Stack>
        );
      })}
    </>
  );
}

/**
 * Заглушка таблиці, яку ще не змонтовано (`X-39`).
 *
 * ⛔ Живцем на стенді: документ показував ~90 однакових смуг-скелетів, що
 * мерехтіли без жодного слова, — і читалися як «сторінка зависла на
 * завантаженні», хоча нічого не вантажилось: таблиця просто ще не в полі зору.
 * Тепер смуга НЕРУХОМА (анімація скелета каже «чекай», а чекати нема на що) і
 * несе підпис, що саме станеться: таблиця завантажиться, коли до неї
 * прогорнуть.
 *
 * ⚠ Висота — та сама `60vh`: від неї залежить сам механізм лінивого монтування
 * (коментар `TableSlotMinHeight`), і компактніша заглушка вмістила б у екран
 * більше слотів, ніж таблиць, — тобто змонтувала б їх усі одразу.
 */
export function LazyTablePlaceholder({
  onLoad,
  onFocus,
}: {
  /** Монтує сітку негайно (клавіатурний шлях, T3-10). Без нього кнопки немає. */
  readonly onLoad?: () => void;
  /** Фокус потрапив на кнопку заглушки. */
  readonly onFocus?: () => void;
} = {}): JSX.Element {
  return (
    <Box pos="relative" data-testid="lazy-table-placeholder">
      <Skeleton height="60vh" radius="sm" animate={false} />
      {/* ⚠ Колір тексту теми, не `dimmed`: блідий на сірій смузі скелета не
          дотягував би до AA. */}
      <Text size="sm" pos="absolute" top="var(--mantine-spacing-md)" left="var(--mantine-spacing-md)">
        {t('grid.tableLoadsOnScroll')}
      </Text>
      {onLoad !== undefined && (
        <Button
          variant="default"
          pos="absolute"
          top="calc(var(--mantine-spacing-md) + 2rem)"
          left="var(--mantine-spacing-md)"
          onFocus={onFocus}
          onClick={onLoad}
        >
          {t('grid.tableLoadNow')}
        </Button>
      )}
    </Box>
  );
}

/**
 * ✎ DOCUX L6-клієнт (контракт doc-ux-server): порожні обов'язкові входи КОЖНОЇ таблиці аркуша — з сервера, по всіх рядках.
 * Змонтована сітка публікує власну модель (сервер + миттєві правки); за незмонтовані таблиці публікує цей вузол —
 * лічильник «Submit», F8 і вкладка аркуша бачать увесь аркуш. Таблиця, чий перелік ще не прийшов чи не прочитався, —
 * «ще не перевірено» (рядок «Cannot submit…» каже про неї прямо).
 */
function RequiredInputsPublisher({
  documentId,
  periodKey,
  tables,
  mounted,
}: {
  readonly documentId: number;
  readonly periodKey: number;
  readonly tables: readonly DocumentTableDto[];
  readonly mounted: ReadonlySet<number>;
}): null {
  // ✎ perf-missing-inputs-panel: ОДИН запит на документ і період (доти — по запиту на таблицю: doc 96 ~83 на період); перелік
  // розкладається в кеш таблиць, який читають і цей вузол, і змонтовані сітки. Ті самі вузли аркушів документа (ключ однаковий)
  // спільно чекають один запит.
  const queryClient = useQueryClient();
  const batch = useQuery({
    queryKey: documentRequiredInputsKey(documentId, periodKey),
    queryFn: () => getDocumentRequiredInputs(documentId, periodKey),
    retry: false,
    staleTime: 30_000,
    // Повернення у вікно (з Excel) перечитувало б перелік; свіжість після правки дає `refreshRequiredInputsAfterSave`.
    refetchOnWindowFocus: false,
  });
  useEffect(() => {
    // Відповідь без очікуваної форми (старший сервер, заглушка) — таблиці лишаються «не перевірено», а не збій сторінки.
    if (batch.data !== undefined && Array.isArray(batch.data.tables)) {
      seedRequiredInputs(queryClient, documentId, batch.data, batch.dataUpdatedAt);
    }
  }, [batch.data, batch.dataUpdatedAt, documentId, queryClient]);
  // Кеш таблиць — без власного запиту: його наповнює перелік документа, а після збереження рядка — перечитування таблиці.
  const required = useQueries({
    queries: tables.map((table) => ({
      queryKey: requiredInputsKey(documentId, table.tableInstanceId),
      queryFn: () => getRequiredInputs(documentId, table.tableInstanceId),
      enabled: false,
    })),
  });
  const requiredSignature = required.map((query) => query.dataUpdatedAt).join(',');
  const mountedSignature = [...mounted].sort((a, b) => a - b).join(',');
  useEffect(() => {
    let unknown = 0;
    tables.forEach((table, index) => {
      if (mounted.has(table.tableInstanceId)) return;
      const raw = required[index]?.data;
      // Відповідь без очікуваної форми (старший сервер, заглушка) — «не перевірено», а не збій сторінки.
      const data = raw !== null && raw !== undefined && Array.isArray(raw.cells) ? raw : undefined;
      if (data === undefined) {
        unknown += 1;
        clearNeedsInput(table.tableInstanceId, periodKey);
        return;
      }
      publishNeedsInput({
        tableInstanceId: table.tableInstanceId,
        tableDefId: table.tableDefId,
        periodKey,
        order: table.tableInstanceId,
        labelOffset: 0,
        cells: data.cells.map((cell, position) => ({
          rowKey: cell.rowKey,
          columnCode: cell.columnCode,
          level: cell.level === 'block' ? ('block' as const) : ('warn' as const),
          source: 'methodology' as const,
          methodologies: cell.methodologies,
          rowIndex: position,
          columnIndex: 0,
        })),
      });
      // ✎ Сервер обрізав перелік (стеля відповіді) — таблицю перевірено не до кінця: рядок «Cannot submit…» це каже.
      if (data.truncated) unknown += 1;
    });
    publishUnmountedTables(unknown);
    // `required` — масив нового посилання щорендеру; підпис — час даних кожного запиту.
  }, [requiredSignature, mountedSignature, tables, periodKey]);
  useEffect(() => () => publishUnmountedTables(0), []);

  return null;
}
