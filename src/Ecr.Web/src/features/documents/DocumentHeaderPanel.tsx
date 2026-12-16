import { lazy, Suspense, useEffect, useMemo, useRef, useState, type JSX } from 'react';
import { createPortal } from 'react-dom';
import { useHeadSlot } from './header/headSlots';
import { publishRequiredHeader } from './header/headSignals';
import {
  Alert,
  Badge,
  Button,
  Checkbox,
  Collapse,
  Group,
  List,
  Select,
  SimpleGrid,
  Stack,
  Text,
  TextInput,
  Title,
  UnstyledButton,
} from '@mantine/core';
import { useMutation, useQueries, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import type { RegistryEntryDto, UnitRef } from '@/api/types';
import { coerce } from '@/features/grid/edits';
import { followRecalculation, useRecalculationStatus } from '@/features/grid/useCellPatch';
import { cellText, sameCellValue, sameDateValue } from '@/features/grid/cellValue';
import { can, useSession } from '@/shared/session/useSession';
import { lookupCellDisplay } from '@/features/grid/LookupCellEditor';
import { unlistedIdsOf, useUnlistedLookupLabels } from '@/features/grid/unlistedLookupEntries';
import { unitCellDisplay } from '@/features/grid/UnitCellEditor';
import { formatDateOnly, parseDateOnly, todayDateOnly } from '@/shared/format';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showDone } from '@/shared/ui/notify';
import { registerUnsavedSource } from '@/shared/ui/unsavedSources';
import { headerFieldRefusal } from './headerFieldRefusal';
import { HeaderPermitSection } from '@/features/permits/history/HeaderPermitSection';
import { LookupEntriesStaleTimeMs } from '@/features/registries/api';
import { entryLabelsOf } from '@/features/registries/lookupEntryLabels';
import { useLookupTargetsSource, usesDocumentWindow } from '@/features/registries/lookupTargets';
import {
  bilingualLabel,
  ContractOrder,
  contractKeyOf,
  isContractReadOnly,
  splitContractFields,
  type ContractKey,
} from './contractSection';

/**
 * Шапка документа: поля версії шаблону разом із поточними значеннями
 * (контракт від серверної сесії, `schema.d.ts`).
 *
 * ⛔ Визначення полів (які саме поля є у версії шаблону) заводить і редагує
 * ІНША сесія — адмінський редактор над `GET/PUT …/template-versions/{id}
 * /header-fields` (паралельна задача). Цей файл лише СПОЖИВАЄ значення
 * КОНКРЕТНОГО документа через `GET/PATCH …/documents/{id}/header` і не знає
 * структури версії напряму.
 *
 * ✎ Поле типу `Lookup` тепер показується й редагується повноцінним picker'ом
 * (`Select`), не сирим числом `ValueRegistryEntryId`: сервер (`4f167396`)
 * почав заповнювати `DocumentHeaderFieldDto.lookupRegistryDefId`, і клієнт
 * резолвить людську назву обраного запису ТИМ САМИМ шляхом, що вже діє для
 * Lookup-КОМІРОК сітки (`DocumentGrid.tsx` + `LookupCellEditor.ts`, директива
 * registry-lookup, PR A4): `GET /api/v1/registries` (ID → код), тоді
 * `GET /api/v1/registries/{code}/entries` (код → записи), і `entry.display`
 * як підпис. `lookupCellDisplay` (той самий файл, звідси лише ЧИТАЄТЬСЯ,
 * не редагується — умова задачі) дає той самий фолбек на сирий ідентифікатор
 * для запису, якого в довіднику більше немає.
 *
 * ⚠ `lookupRegistryDefId` формально й далі `null`-опційний у контракті
 * (поле не Lookup, або Lookup без довідника) — захисно деградує до старого
 * поводження: сире число текстом (нижче, `HeaderFieldInput`).
 */

type DocumentHeaderDto = components['schemas']['DocumentHeaderDto'];
type DocumentHeaderField = components['schemas']['DocumentHeaderFieldDto'];
type PatchHeaderField = components['schemas']['PatchHeaderField'];
type HeaderRecalculationJob = components['schemas']['HeaderRecalculationJobDto'];

/**
 * B35 W-2: за якою з поставлених правкою шапки задач показувати статус «перераховується / перераховано».
 * Задача періоду, який показує сторінка; без нього (чи без задачі на нього) — остання поставлена: правка шапки
 * перераховує всі відкриті періоди документа (річний HSE401 — до 12), а рядок статусу один.
 * `null` — нічого не поставлено, і статус попередньої правки гасне (як у сітці, `BE-05`).
 */
function shownRecalculationJob(
  jobs: readonly HeaderRecalculationJob[] | null | undefined,
  periodKey: number | undefined,
): string | null {
  const usable = (jobs ?? []).filter((job) => job.jobId.length > 0);
  const own = periodKey === undefined ? undefined : usable.find((job) => job.periodKey === periodKey);

  return (own ?? usable.at(-1))?.jobId ?? null;
}

/** Скільки пунктів Lookup-поля шапки показується одночасно (C1-04). */
const LookupOptionsLimit = 50;

/** Стабільне посилання на порожній перелік — поле без довідника (ще
 * завантажується/немає) не отримує новий масив на кожен рендер. */
const EmptyLookupEntries: readonly RegistryEntryDto[] = [];

/** Поле дати — за `import()`, той самий прийом, що `pages/admin/PeriodsPage.tsx`.
 *
 * ⛔ `@mantine/dates` тягне `dayjs`; панель і без того лінива (підключена
 * `React.lazy` у `DocumentPage.tsx`), але статичний імпорт цього модуля
 * усередині неї означав би, що дата вантажиться разом із рештою панелі для
 * КОЖНОГО документа — навіть того, у якого серед полів шапки дати немає
 * взагалі. */
const DateInput = lazy(async () => {
  const module = await import('@/shared/dates/DateInputWithStyles');

  return { default: module.DateInput };
});

/** Шапка документа: `GET /api/v1/documents/{id}/header` (право `Document.View`). */
function documentHeader(documentId: number): Promise<DocumentHeaderDto> {
  return apiFetch<DocumentHeaderDto>(`/api/v1/documents/${String(documentId)}/header`);
}

/**
 * Запис шапки: `PATCH /api/v1/documents/{id}/header` — грант `Write` на
 * проєкт документа, без окремого функціонального права (як `PATCH …/cells`).
 *
 * ⛔ `baseVersion` — версія з ТОГО `GET`, на якому людина правила (C2). Без неї
 * сервер відмовляє `422`, а із застарілою — `409 ECR-DOC-0409`: дві правки
 * шапки більше не затирають одна одну мовчки.
 */
function patchDocumentHeader(
  documentId: number,
  fields: readonly PatchHeaderField[],
  baseVersion: string,
): Promise<DocumentHeaderDto> {
  return apiFetch<DocumentHeaderDto>(`/api/v1/documents/${String(documentId)}/header`, {
    method: 'PATCH',
    body: JSON.stringify({
      fields: [...fields],
      baseVersion,
    } satisfies components['schemas']['PatchDocumentHeaderRequest']),
  });
}

/**
 * Чернетка одного поля: для `Bool`/`Date` — значення в домені контракту
 * (`boolean | null`, `string | null`); для решти типів — СИРИЙ ТЕКСТ поля
 * вводу, до приведення (`coerce`, `features/grid/edits.ts`, — той самий
 * приймач, що й для правки комірки сітки того самого типу).
 *
 * ⚠ Текст, а не приведене значення: приведення на кожне натискання клавіші
 * означало б, що поле `Decimal` губить проміжний ввід («1.» ще не число) —
 * той самий аргумент, що для комірок сітки (`edits.ts`, `captureEdit`
 * приводить лише при ЗАХОПЛЕННІ правки, не на кожен символ).
 */
type Draft = Record<string, unknown>;

function draftOf(fields: readonly DocumentHeaderField[]): Draft {
  const draft: Draft = {};

  for (const field of fields) {
    if (field.dataType === 'Bool') {
      draft[field.code] = field.value === true ? true : field.value === false ? false : null;
    } else if (field.dataType === 'Date') {
      draft[field.code] = typeof field.value === 'string' ? field.value : null;
    } else {
      draft[field.code] = cellText(field.value);
    }
  }

  return draft;
}

/** Чернетку поля — до значення в домені контракту (те, що йде в PATCH і в порівняння). */
function effectiveValueOf(field: DocumentHeaderField, raw: unknown): unknown {
  if (field.dataType === 'Bool' || field.dataType === 'Date') return raw;

  return coerce(typeof raw === 'string' ? raw : '', field.dataType);
}

/**
 * Чи значення поля справді змінилося.
 *
 * ⛔ Порожній рядок і `null` зведені НАВМИСНО: `DocumentHeaderFieldDto.value`
 * сам не розрізняє «ще не заповнили» й «явно стерли» (коментар контракту), а
 * початкова чернетка текстового поля без значення — порожній рядок
 * (`cellText(null) === ''`). Без цього зведення непорушене порожнє поле
 * вважалося б «зміненим» на кожному відкритті панелі.
 */
function sameHeaderValue(field: DocumentHeaderField, a: unknown, b: unknown): boolean {
  const normalize = (value: unknown): unknown => (value === '' ? null : value);

  // ⚠ T7-01: `Date` сервер віддає як `2026-10-07T00:00:00`, а поле повертає `2026-10-07` — та
  // сама дата (той самий `sameDateValue`, що для комірок сітки), інакше повторний вибір того
  // самого дня позначав би шапку зміненою.
  if (field.dataType === 'Date') return sameDateValue(normalize(a), normalize(b));

  return sameCellValue(normalize(a), normalize(b));
}

/**
 * Поле шапки, яке змінили ОБИДВА — людина в чернетці й хтось інший на сервері — і
 * по-різному (`D1-04`). Значення — у формі чернетки (`draftOf`): так їх показує
 * поле вводу й так їх повертає «Взяти чинне».
 */
interface HeaderConflict {
  readonly code: string;
  readonly mine: unknown;
  readonly theirs: unknown;
}

/**
 * Злиття після `409` (`D1-04`): чинні значення сервера — основа, правки людини —
 * поверх них, а поля, змінені обома по-різному, — окремим переліком.
 *
 * @param base Поля, з яких людина почала правити (стара точка відліку).
 * @param fresh Чинні поля сервера.
 * @param mine Чернетка людини.
 */
function mergeAfterConflict(
  base: readonly DocumentHeaderField[],
  fresh: readonly DocumentHeaderField[],
  mine: Draft,
): { draft: Draft; conflicts: HeaderConflict[] } {
  const baseByCode = new Map(base.map((field) => [field.code, field] as const));
  const freshDraft = draftOf(fresh);
  const draft: Draft = { ...freshDraft };
  const conflicts: HeaderConflict[] = [];

  for (const field of fresh) {
    const was = baseByCode.get(field.code);
    if (was === undefined) continue;

    const myValue = effectiveValueOf(field, mine[field.code]);

    // Людина поля не міняла — воно йде за сервером.
    if (sameHeaderValue(field, myValue, was.value)) continue;

    draft[field.code] = mine[field.code];

    const changedByThem = !sameHeaderValue(field, field.value, was.value);
    if (changedByThem && !sameHeaderValue(field, myValue, field.value)) {
      conflicts.push({ code: field.code, mine: mine[field.code], theirs: freshDraft[field.code] });
    }
  }

  return { draft, conflicts };
}

/** Значення поля в рядку конфлікту: порожнє — словом, а не порожнім місцем. */
function conflictValueText(field: DocumentHeaderField, raw: unknown): string {
  if (field.dataType === 'Bool') {
    if (raw === true) return t('document.header.conflictYes');
    if (raw === false) return t('document.header.conflictNo');
  }

  if (raw === null || raw === undefined || raw === '') return t('document.header.conflictNoValue');

  return typeof raw === 'string' || typeof raw === 'number' ? String(raw) : cellText(raw);
}

/** Тіло `PatchHeaderField` для одного зміненого поля. */
function patchFieldOf(field: DocumentHeaderField, value: unknown): PatchHeaderField {
  return value === null
    ? { code: field.code, isEmpty: true, value: null }
    : { code: field.code, isEmpty: false, value };
}

/**
 * Поля з відповіді — захищено від будь-якої форми, крім очікуваної.
 *
 * ⛔ Не педантизм: у ТЕСТОВИХ заглушках клієнта URL `…/documents/{id}/header`
 * — підрядок уже наявного `url.includes('…/documents/{id}')`
 * (`DocumentPage.staleValidation.test.tsx` і, ймовірно, інші файли сторінки,
 * що мокають fetch тим самим прийомом), тож немокнутий запит шапки тихо
 * отримує тіло `DocumentSummary` — об'єкт БЕЗ `fields`. `for…of undefined`
 * ламав увесь `DocumentPage` без межі помилки (знайдено повним прогоном
 * `npm test`, не тестом самої панелі — той мокає `/header` явно). Правити
 * кожен чужий тестовий файл поза дозволеним списком заборонено умовами
 * задачі; захист тут — єдине місце, що лікує всі такі файли одразу.
 */
function fieldsOf(dto: DocumentHeaderDto | null | undefined): readonly DocumentHeaderField[] {
  return dto !== null && dto !== undefined && Array.isArray(dto.fields) ? dto.fields : [];
}

/** Ідентифікатор шапки в реєстрі джерел незбережених змін (`unsavedSources.ts`). */
const HeaderUnsavedSourceId = 'document-header';

/**
 * Зберегти змінену шапку при виході (`UnsavedGuard`) і дочекатися результату.
 *
 * ⚠ Та сама семантика, що `flush` сітки (`autosave.ts`): `true` — нічого
 * незбереженого не лишилось; `false` — лишилось (відмова сервера, зокрема
 * `422` на невалідне поле, `409`, або не встигли за `timeoutMs`). На `false`
 * сторож показує діалог «є незбережені зміни», а не йде мовчки.
 */
async function flushHeaderDraft(
  current: {
    readonly dirtyPatch: readonly PatchHeaderField[];
    readonly saveAsync: (fields: readonly PatchHeaderField[]) => Promise<DocumentHeaderDto>;
  },
  timeoutMs: number,
): Promise<boolean> {
  if (current.dirtyPatch.length === 0) return true;

  let timer: ReturnType<typeof setTimeout> | undefined;
  const timeout = new Promise<boolean>((resolve) => {
    timer = setTimeout(() => resolve(false), timeoutMs);
  });

  try {
    return await Promise.race([
      current.saveAsync(current.dirtyPatch).then(
        () => true,
        () => false,
      ),
      timeout,
    ]);
  } finally {
    clearTimeout(timer);
  }
}

export interface DocumentHeaderPanelProps {
  /** Документ, чию шапку показуємо. */
  readonly documentId: number;

  /**
   * Той самий грант `Write` на проєкт, яким сервер приймає `PATCH …/header` —
   * без окремого функціонального права, дзеркало `hasProjectWriteGrant`
   * (`BusinessKeyChangeAction.tsx`), яке рахує сервер через
   * `IAccessDecisionService` для `PATCH …/cells`.
   */
  readonly canEdit: boolean;

  /**
   * ✎ UI-16: згорнута секція з підсумком значень у заголовку (KIT §1 п.4,
   * §6.7 `E.Collapsible`). Сторінка документа вмикає; за замовчуванням —
   * розгорнута панель, як і раніше.
   */
  readonly collapsible?: boolean;

  /**
   * ✎ RC15-A: BusinessKey документа — «File Number» секції «Contract». Не поле шапки,
   * лише для читання; без нього рядка File Number у секції немає.
   */
  readonly businessKey?: string;

  /** ✎ RC15-A: версія шаблону документа — «Version» секції «Contract», лише для читання. */
  readonly templateVersion?: string | undefined;

  /** ✎ B74 P4 (D-576): код шаблону документа — «Template» секції «Contract», лише для читання. */
  readonly templateCode?: string | undefined;

  /**
   * ✎ RC16-Z35: людина запустила перевірку документа (Validate) — порожні обов'язкові поля
   * підсвічуються помилкою одразу, не чекаючи, поки в кожне заглянуть.
   */
  readonly showRequiredErrors?: boolean;
  /** Лічильник запитів «відкрити шапку» (клік по знахідці шапки в Issues): зростання розгортає секцію. */
  readonly openRequest?: number | undefined;
  /**
   * Feature (j) Ship 2 (jh1): the period the page shows (`YYYYMM`). With it, a header permit field shows its permit
   * history and «Add permit from date…» (a mid-month change makes the relying tables split the month).
   */
  readonly periodKey?: number | undefined;
}

/**
 * Панель шапки документа на `DocumentPage.tsx`: значення полів версії
 * шаблону (`GET …/header`) з можливістю правки (`PATCH …/header`).
 *
 * ⛔ Порожній перелік полів — НЕ помилка (комент контракту), а «у цього
 * документа шапки немає»: панель тоді не малюється ЗОВСІМ, а не показує
 * порожню картку із заголовком і без жодного поля (`D15-06`).
 */
const FieldBoxStyle = { display: 'contents' } as const;

export function DocumentHeaderPanel({
  documentId,
  canEdit,
  collapsible = false,
  businessKey,
  templateVersion,
  templateCode,
  showRequiredErrors = false,
  openRequest,
  periodKey,
}: DocumentHeaderPanelProps): JSX.Element | null {
  const queryClient = useQueryClient();
  // ✎ doc-header-redesign: згорнута «Document header» — кнопкою в ряду «Next step» шапки; тіло розгортається тут.
  const toggleSlot = useHeadSlot('header');
  // ✎ RC16-Z35: поля, з яких людина вже пішла (blur) — помилка «обов'язкове» з'являється після цього.
  const [touched, setTouched] = useState<ReadonlySet<string>>(() => new Set());
  const markTouched = (code: string): void =>
    setTouched((current) => (current.has(code) ? current : new Set(current).add(code)));

  const header = useQuery({
    queryKey: ['document-header', documentId],
    queryFn: () => documentHeader(documentId),
  });

  // ⛔ Той самий резолв, що `DocumentGrid.tsx` для Lookup-колонок сітки
  // (директива registry-lookup, PR A4): `lookupRegistryDefId` — це ID
  // довідника, а записи адресуються КОДОМ (`GET …/registries/{code}/entries`),
  // тож резолв іде у два кроки — перелік довідників (ID → код) один раз,
  // потім по одному запиту записів НА ДОВІДНИК (кілька полів шапки можуть
  // ділити той самий довідник).
  const lookupRegistryDefIds = useMemo(
    () => [
      ...new Set(
        fieldsOf(header.data)
          .filter(
            (field) =>
              field.dataType === 'Lookup' &&
              field.lookupRegistryDefId !== null &&
              field.lookupRegistryDefId !== undefined,
          )
          .map((field) => field.lookupRegistryDefId as number),
      ),
    ],
    [header.data],
  );

  // ⛔ Довідники читає `Registry.View`. Глобального права немає — питаємо цілі САМЕ цього документа: право з ролі на проєкт
  // (заступник) знає лише сервер. Не дав — значення Lookup показується нейтральним текстом без id і без банера.
  // Профіль ще в дорозі — запитів немає; профіль не прочитався — поводження як раніше (дозволено).
  const session = useSession();
  const registryAccess: 'pending' | 'yes' | 'no' = session.isPending
    ? 'pending'
    : session.data === undefined || can(session.data, 'Registry.View')
      ? 'yes'
      : 'no';

  // ✎ Permits: поле шапки може вказувати на шапку типу дозволу (`PRM_<TYPE>`) — звичайний перелік довідників її
  // ховає, тож id → код резолвиться через цілі Lookup (`includePermitHeaders`).
  const { query: lookupTargets, accessDocumentId } = useLookupTargetsSource(documentId);
  const registriesList = useQuery({
    ...lookupTargets,
    enabled: lookupRegistryDefIds.length > 0 && registryAccess !== 'pending',
  });

  const lookupRegistryCodes = useMemo(() => {
    const byId = new Map(
      (registriesList.data ?? []).map((registry) => [registry.id, registry] as const),
    );
    return lookupRegistryDefIds
      .map((id) => {
        const registry = byId.get(id);
        return {
          id,
          code: registry?.code,
          isTemporal: registry?.isTemporal ?? false,
          inProjectWindow: registry !== undefined && usesDocumentWindow(registry),
        };
      })
      .filter(
        (entry): entry is { id: number; code: string; isTemporal: boolean; inProjectWindow: boolean } =>
          entry.code !== undefined,
      );
  }, [lookupRegistryDefIds, registriesList.data]);

  /** Без права на довідник поля (ні глобального, ні з ролі на проєкт): назви немає, id не показуємо (і доки цілі документа в дорозі). */
  const lookupDenied = (field: DocumentHeaderField): boolean =>
    registryAccess === 'no' && !lookupRegistryCodes.some((registry) => registry.id === field.lookupRegistryDefId);

  /*
   * ⛔ Дефект живого прогону: `GET …/entries` вимагав `asOf` БЕЗУМОВНО, і цей
   * піцкер його не надсилав НІКОЛИ — сервер (фікс у `GetRegistryEntriesHandler.cs`,
   * той самий PR) відмовляв `422` для КОЖНОГО довідника, включно з
   * нетемпоральним. Тепер `asOf` іде лише для ТЕМПОРАЛЬНОГО довідника.
   *
   * ⚠ Дата — сьогоднішня КЛІЄНТА, а НЕ дата періоду документа. Різниця з
   * `DocumentGrid.tsx` (там — кінець періоду) не смак: `DocumentHeaderPanel`
   * отримує лише `documentId`/`canEdit` (`DocumentHeaderPanelProps` вище) —
   * `DocumentPage.tsx` не передає `periodKey`, і сам ендпоінт шапки
   * (`GET …/documents/{id}/header`) період не приймає: шапка належить
   * ДОКУМЕНТУ, а не конкретному періоду (на відміну від таблиць аркушів,
   * `ФВ-3.6`). Провести `periodKey` сюди означало б розширити
   * `DocumentPage.tsx` — файл поза дозволеним списком цієї задачі. Якщо
   * шапка колись отримає дату періоду — замінити тут одним рядком.
   */
  const lookupAsOf = todayDateOnly();

  const lookupEntriesQueries = useQueries({
    queries: lookupRegistryCodes.map(({ code, isTemporal, inProjectWindow }) => {
      // ✎ Permits: перелік дозволів — у ВІКНІ проєкту документа (сервер бере межі з документа): лише активні й чинні
      // бодай день вікна, як і приймає збереження шапки (`ECR-HDR-4223`). Чернетки (Draft) не пропонуються ніколи.
      // Те саме для групи типів (`PRMG_*`): її піклер — обʼєднання дозволів складу у тому ж вікні. Вид цілі — `kind` сервера.
      if (inProjectWindow) {
        const permitsUrl = `/api/v1/registries/${encodeURIComponent(code)}/entries`;

        return {
          queryKey: [...queryKeys.registries.entries(code), 'document', documentId],
          queryFn: () =>
            apiFetch<RegistryEntryDto[]>(`${permitsUrl}?documentId=${String(documentId)}`),
          staleTime: LookupEntriesStaleTimeMs,
        };
      }

      const asOf = isTemporal ? lookupAsOf : null;

      // ⚠ Базовий шлях — ОКРЕМИЙ шаблонний рядок, без `?asOf=` усередині:
      // `EndpointCoverageTests.Кожна_адреса_яку_викликає_клієнт_існує_на_сервері`
      // бере ВЕСЬ вміст МІЖ парою лапок як адресу — рядок запиту в тому
      // самому літералі виглядав би для неї окремим неіснуючим маршрутом.
      const baseUrl = `/api/v1/registries/${encodeURIComponent(code)}/entries`;
      const params = new URLSearchParams();
      if (asOf !== null) params.set('asOf', asOf);
      if (accessDocumentId !== null) params.set('accessDocumentId', String(accessDocumentId));
      const query = params.toString();

      return {
        queryKey: [
          ...queryKeys.registries.entries(code),
          asOf,
          ...(accessDocumentId === null ? [] : ['access', accessDocumentId]),
        ],
        queryFn: () => apiFetch<RegistryEntryDto[]>(query === '' ? baseUrl : `${baseUrl}?${query}`),
        // ⛔ AN-108 / P2-04: та сама свіжість, що в сітці (один ключ для нетемпорального довідника). Дефолт 30 с
        // цього спостерігача перекачував довідник (до 50 тис. записів) на кожне повернення у вкладку.
        staleTime: LookupEntriesStaleTimeMs,
      };
    }),
  });

  const lookupEntriesByRegistryId = useMemo(() => {
    const map = new Map<number, readonly RegistryEntryDto[]>();
    lookupRegistryCodes.forEach(({ id }, index) => {
      const entries = lookupEntriesQueries[index]?.data;
      if (entries !== undefined) map.set(id, entries);
    });

    return map;
  }, [lookupRegistryCodes, lookupEntriesQueries]);

  // ⚠ Чи довідник конкретного поля ще завантажується — окремо від глобальної
  // `registriesList.isPending`, бо кожен запис довідника йде своїм запитом
  // (`lookupEntriesQueries`). Реєстр, якого немає серед `lookupRegistryCodes`
  // (перелік довідників довантажився, а САМ довідник у ньому відсутній —
  // видалили) НЕ вважається «завантажується»: дані вже остаточні, просто
  // порожні.
  const lookupPendingByRegistryId = useMemo(() => {
    const map = new Map<number, boolean>();
    lookupRegistryCodes.forEach(({ id }, index) => {
      map.set(id, lookupEntriesQueries[index]?.isPending ?? false);
    });

    return map;
  }, [lookupRegistryCodes, lookupEntriesQueries]);

  /*
   * ⚠ Той самий банер, що `DocumentGrid.tsx` для Lookup-колонок сітки:
   * відмова довідника — НЕ те саме, що «поле без довідника» і не те саме, що
   * «довідник порожній» (`gridColumns`-коментар того файлу пояснює чому це
   * дорожчий клас помилки — шапку бачить оператор щодня, а не адміністратор).
   */
  const lookupTargetsDenied =
    registryAccess === 'no' && registriesList.error instanceof EcrApiError && registriesList.error.problem.status === 403;
  const lookupError =
    lookupRegistryDefIds.length > 0 && registryAccess !== 'pending' && !lookupTargetsDenied
      ? (registriesList.error ?? lookupEntriesQueries.find((query) => query.error !== null)?.error ?? null)
      : null;

  const refetchLookups = (): void => {
    void registriesList.refetch();
    lookupEntriesQueries.forEach((query) => void query.refetch());
  };

  /*
   * ⛔ `R-01`: поле шапки типу `Unit` було текстовим полем — `kg` набрати
   * можна, а зберегти ні: сервер чекає ідентифікатор одиниці. Перелік одиниць
   * — той самий запит (`['units']`), що й у сітки, і лише тоді, коли таке
   * поле справді є.
   */
  const hasUnitFields = fieldsOf(header.data).some((field) => field.dataType === 'Unit');
  const units = useQuery({
    queryKey: queryKeys.units.all(),
    queryFn: () => apiFetch<UnitRef[]>('/api/v1/units'),
    enabled: hasUnitFields,
    staleTime: 60 * 60 * 1000,
  });

  const [draft, setDraft] = useState<Draft>({});

  /*
   * ⛔ Аудит U13: точка відліку чернетки — ТА відповідь сервера, на якій
   * людина почала правити (разом із її `version`), а не будь-яка остання.
   * Доти чернетка наповнювалась лише раз на документ, а «змінено» рахувалось
   * проти ОСТАННЬОЇ відповіді: фоновий перезапит (фокус вікна) із чужою
   * правкою робив непорушене поле «зміненим» — і «Зберегти» мовчки повертало
   * старе значення, ще й із НОВОЮ `baseVersion`, тобто без `409`.
   */
  const [seed, setSeed] = useState<{ documentId: number; dto: DocumentHeaderDto } | null>(null);
  const seedFields = seed !== null && seed.documentId === documentId ? fieldsOf(seed.dto) : [];

  /*
   * A1-02: поля дати, у яких набрано нерозібраний текст. Поле не змінює значення, доки текст не
   * дата, тож «Зберегти» записало б СТАРУ дату поруч із відмовою під полем — збереження вимкнене.
   */
  const [invalidDates, setInvalidDates] = useState<ReadonlySet<string>>(() => new Set());
  // ✎ UI-16: розгорнуто вручну; примусово — див. `mustStayOpen` нижче.
  const [opened, setOpened] = useState(false);
  const lastOpenRequest = useRef(openRequest);
  useEffect(() => {
    if (openRequest === lastOpenRequest.current) return;
    lastOpenRequest.current = openRequest;
    setOpened(true);
    document.querySelector('[data-testid="document-header-panel"]')?.scrollIntoView?.({ block: 'nearest' });
  }, [openRequest]);
  const markInvalidDate = (code: string, invalid: boolean): void =>
    setInvalidDates((current) => {
      if (current.has(code) === invalid) return current;
      const next = new Set(current);
      if (invalid) next.add(code);
      else next.delete(code);
      return next;
    });

  const dirty = seedFields.filter(
    (field) => !sameHeaderValue(field, effectiveValueOf(field, draft[field.code]), field.value),
  );

  // ⚠ Наповнюється при зміні відповіді, а не в ефекті (той самий прийом, що
  // `RegistryEntryEditor.tsx`): ефект дав би зайвий рендер із порожньою
  // чернеткою, і поля на мить показали б порожні значення.
  //
  // ⛔ Змінену чернетку відповідь перезапиту НЕ перезаписує (той самий
  // принцип, що `GrantsPanel.tsx`, U6): інакше незбережене зникало б мовчки.
  // Незмінена — іде за сервером, щоб показувати чинні значення.
  //
  // ⛔ `fieldsOf` (не сире `header.data.fields`) — захист від форми відповіді,
  // якої компонент не очікував: коментар над `fieldsOf` описує, чому саме.
  if (
    header.data !== undefined &&
    (seed === null ||
      seed.documentId !== documentId ||
      (seed.dto !== header.data && dirty.length === 0))
  ) {
    setSeed({ documentId, dto: header.data });
    setDraft(draftOf(fieldsOf(header.data)));
  }

  /*
   * ⛔ AN-104 (`D1-04`): поля, які людина змінила, а хтось інший тим часом змінив
   * ІНАКШЕ (`409` на збереженні). Доти `409` замінював УСЮ чернетку значеннями
   * сервера: набране зникало, порівняти «моє / чинне» ніде, а сторож переходу
   * (`flushHeaderDraft` → `409`) бачив уже «чисту» чернетку й відпускав людину без
   * лічильника втрати.
   */
  const [headerConflict, setHeaderConflict] = useState<readonly HeaderConflict[]>([]);

  function adopt(dto: DocumentHeaderDto): void {
    setSeed({ documentId, dto });
    setDraft(draftOf(fieldsOf(dto)));
    setHeaderConflict([]);
  }

  /*
   * ⛔ B35 W-2: правка шапки ставить перерахунок кожного відкритого періоду (`HDR.*` читають формули), а
   * відповідь доти про задачі мовчала — обчислені комірки на екрані лишалися старими до F9. Тепер кожну задачу
   * веде той самий фоновий слідкувач, що й після правки комірки чи імпорту (`followRecalculation`, N-1, W-1): по
   * завершенні він перечитує зрізи записаних періодів (`settleRecalculation`) — і переживає розмонтування панелі.
   * Рядок статусу — `useRecalculationStatus` (ключі `grid.recalculat…`, як у сітки), без власного таймера.
   */
  const [recalculationJobId, setRecalculationJobId] = useState<string | null>(null);
  const recalc = useRecalculationStatus(recalculationJobId);

  const save = useMutation({
    mutationFn: (fields: readonly PatchHeaderField[]) =>
      patchDocumentHeader(documentId, fields, seed?.dto.version ?? header.data?.version ?? ''),
    onSuccess: (result) => {
      queryClient.setQueryData(['document-header', documentId], result);
      adopt(result);
      for (const job of result.recalculationJobs ?? []) {
        if (job.jobId.length > 0) followRecalculation(queryClient, job.jobId, documentId, job.periodKey);
      }
      setRecalculationJobId(shownRecalculationJob(result.recalculationJobs, periodKey));
      showDone(t('document.header.saved'));
    },
    onError: async (error) => {
      // ⛔ Шапку змінив хтось інший (`409`): перечитати ЧИННІ значення — вони стають
      // точкою відліку (нова `baseVersion`), — але набране людиною НЕ стирати
      // (`D1-04`, AN-104). Поля, яких чужа правка не торкалась, лишаються з її
      // значеннями; збіглі показуються «ваше / чинне» (`headerConflict`), і
      // «Зберегти» вимкнене, доки людина не вирішить: перезаписати чуже мовчки
      // повторним збереженням з новою версією не можна.
      if (error instanceof EcrApiError && error.problem.status === 409) {
        const fresh = await header.refetch();
        if (fresh.data === undefined) return;

        const merged = mergeAfterConflict(seedFields, fieldsOf(fresh.data), draft);
        setSeed({ documentId, dto: fresh.data });
        setDraft(merged.draft);
        setHeaderConflict(merged.conflicts);
      }
    },
  });

  const dirtyPatch = dirty.map((field) => patchFieldOf(field, effectiveValueOf(field, draft[field.code])));

  // ⚠ Знімок для `UnsavedGuard`: він читає стан у момент виклику (перехід,
  // закриття вкладки), а не той, що був при реєстрації.
  const latest = useRef({ dirtyPatch, saveAsync: save.mutateAsync });
  useEffect(() => {
    latest.current = { dirtyPatch, saveAsync: save.mutateAsync };
  });

  /*
   * ⛔ Аудит U13: шапка — джерело незбережених змін для `UnsavedGuard`
   * (`shared/ui/unsavedSources.ts`), як сітка (`autosave.ts`) і гранти
   * (`GrantsPanel.tsx`). Доти перехід у меню зі зміненою шапкою губив
   * правки мовчки. Джерело зареєстроване РІВНО доки чернетка змінена: після
   * збереження, скасування чи розмонтування реєстрацію знято.
   */
  const hasDirty = dirty.length > 0;
  useEffect(() => {
    if (!hasDirty) return undefined;

    const off = registerUnsavedSource(HeaderUnsavedSourceId, {
      hasUnsaved: () => true,
      unsavedCount: () => latest.current.dirtyPatch.length,
      flush: (timeoutMs) => flushHeaderDraft(latest.current, timeoutMs),
    });

    // ⚠ Закриття вкладки: автозбереження в шапки немає (на відміну від
    // сітки, `registerUnloadFlush`), тож єдиний захист — рідне питання
    // браузера. Невалідну чернетку keepalive-запитом усе одно не зберегти.
    const onUnload = (event: BeforeUnloadEvent): void => {
      if (latest.current.dirtyPatch.length > 0) event.preventDefault();
    };
    window.addEventListener('beforeunload', onUnload);

    return () => {
      off();
      window.removeEventListener('beforeunload', onUnload);
    };
  }, [hasDirty]);

  // ✎ PS-P2 (D-PS-6): закритого запису немає в переліку на дату — його назва
  // добирається окремо («назва (закрито)») замість сирого id. Значення — і
  // збережене, і чернетка: обране в шапці поле показується однаково.
  const unlistedRequests = useMemo(
    () =>
      lookupRegistryCodes.flatMap(({ id, code }) => {
        const ids = unlistedIdsOf(
          seedFields
            .filter((field) => field.dataType === 'Lookup' && field.lookupRegistryDefId === id)
            .map((field) => draft[field.code]),
          lookupEntriesByRegistryId.get(id),
        );

        return ids.length === 0 ? [] : [{ registryId: id, code, ids }];
      }),
    [lookupRegistryCodes, seedFields, draft, lookupEntriesByRegistryId],
  );
  const unlistedLabelsByRegistryId = useUnlistedLookupLabels(unlistedRequests, accessDocumentId);

  // ✎ doc-head-a2 (макет A″, вада 2): скільки обов'язкових полів шапки порожні ЗА ЗБЕРЕЖЕНИМИ значеннями — те саме правило,
  // що сервер застосовує при поданні (`RequiredHeaderCheck`: `IsRequired`, значення порожнє чи пробіли → `ECR-HDR-0422`).
  // Шапка документа показує «Fill N required fields» біля «Submit», а клік розгортає цю секцію й ставить фокус на перше поле.
  const savedMissing = seedFields.filter((field) => field.isRequired && isEmptyHeaderValue(field.value));
  const savedMissingRequired = savedMissing.length;
  const firstMissingCode = savedMissing[0]?.code ?? null;
  const revealRequired = useRef<() => void>(() => undefined);
  useEffect(() => {
    revealRequired.current = () => {
      setOpened(true);
      const panel = document.querySelector<HTMLElement>('[data-testid="document-header-panel"]');
      panel?.scrollIntoView?.({ block: 'nearest' });
      // Поле з'являється після розгортання (Collapse) — фокус у наступному кадрі.
      requestAnimationFrame(() => {
        // `CSS.escape` є не скрізь (jsdom) — код поля в лапках атрибута досить екранувати від лапок і скісних рисок.
        const code = firstMissingCode === null ? null : firstMissingCode.replace(/["\\]/g, '\\$&');
        const box = code === null ? null : panel?.querySelector<HTMLElement>(`[data-header-field-box="${code}"]`);
        box?.querySelector<HTMLElement>('input:not([type="hidden"]), textarea, button')?.focus();
      });
    };
  });
  const [stableReveal] = useState(() => () => revealRequired.current());
  useEffect(() => {
    publishRequiredHeader(savedMissingRequired > 0 ? { missing: savedMissingRequired, reveal: stableReveal } : null);
  }, [savedMissingRequired, stableReveal]);
  useEffect(() => () => publishRequiredHeader(null), []);

  // ⚠ Поки триває перший запит — нічого: сторінка вже показує кілька
  // одночасних завантажень (`summary`/`tables`/`validation`), і ще один
  // скелет тут додав би шуму без інформації (той самий вибір, що
  // `SheetFillSummary`).
  if (header.isPending) return null;

  if (header.error !== undefined && header.error !== null) {
    return <ErrorAlert error={header.error} onRetry={() => void header.refetch()} />;
  }

  // ⚠ Поля — з точки відліку чернетки (`seed`), а не з останньої відповіді:
  // саме з ними порівнюється «змінено», і саме їх людина бачила.
  const fields = seedFields;

  // ⛔ Мутаційний доказ задачі: порожній перелік полів — панелі НЕМАЄ взагалі.
  if (fields.length === 0) return null;

  function setField(code: string, value: unknown): void {
    setDraft((current) => ({ ...current, [code]: value }));
  }

  function resetDraft(): void {
    // ⚠ Скасування — до ОСТАННЬОЇ відомої відповіді сервера, не до старої
    // точки відліку: чужі правки, що приїхали перезапитом, стають видимими.
    if (header.data !== undefined) adopt(header.data);
    setHeaderConflict([]);

    // ⛔ N3-10: відмова збереження тримала секцію розгорнутою (`mustStayOpen`), а «Скасувати» її не знімало -
    // людина не могла згорнути шапку, не зберігши нічого.
    save.reset();
  }

  /*
   * ✎ UI-16: коли секцію НЕ можна тримати згорнутою — людина мусить бачити
   * поле: обов'язкове порожнє, недійсна дата, незбережена правка (не
   * сховати те, що ще не збережено), відмова збереження.
   */
  // ⛔ N3-10: лише те, що людина МОЖЕ заповнити. Без права редагування (`canEdit=false`) і для службових
  // полів Contract (File Number, Version - лише читання) порожнє обов'язкове поле тримало б секцію
  // розгорнутою з причини, яку не зняти.
  const missingRequired = fields.filter(
    (field) =>
      canEdit &&
      !isContractReadOnly(contractKeyOf(field)) &&
      field.isRequired &&
      isEmptyHeaderValue(draft[field.code]),
  );
  // ⛔ AN-96 (хвіст N3-10): `409` лишав `save.error` НАЗАВЖДИ — і після «Взяти чинне» (чернетка збіглась із
  // сервером, нічого не змінено, конфліктів немає) червоний банер про застарілу шапку висів, а секція не
  // згортались (`mustStayOpen`). Відмова-`409` вичерпана, коли її причини немає: правок немає і рішення
  // «ваше / чинне» вже ухвалено. Поки є що вирішувати чи зберігати, банер лишається.
  const staleSaveError =
    save.error instanceof EcrApiError &&
    save.error.problem.status === 409 &&
    dirty.length === 0 &&
    headerConflict.length === 0;
  const saveError = staleSaveError ? null : (save.error ?? null);
  const mustStayOpen =
    missingRequired.length > 0 ||
    invalidDates.size > 0 ||
    dirty.length > 0 ||
    headerConflict.length > 0 ||
    saveError !== null;
  const expanded = !collapsible || opened || mustStayOpen;
  const bodyId = `document-header-body-${String(documentId)}`;

  const summary = fields
    .map((field) => {
      const shown = headerSummaryValue(
        field,
        draft[field.code],
        field.lookupRegistryDefId === null || field.lookupRegistryDefId === undefined
          ? EmptyLookupEntries
          : (lookupEntriesByRegistryId.get(field.lookupRegistryDefId) ?? EmptyLookupEntries),
        units.data ?? null,
        field.lookupRegistryDefId === null || field.lookupRegistryDefId === undefined
          ? undefined
          : unlistedLabelsByRegistryId.get(field.lookupRegistryDefId),
        lookupDenied(field),
        // ✎ AC-4 (submitted-months-view): поки довідник вантажиться, підсумок не показує id замість назви («Area 442»).
        field.lookupRegistryDefId !== null &&
          field.lookupRegistryDefId !== undefined &&
          (registryAccess === 'pending' || (lookupPendingByRegistryId.get(field.lookupRegistryDefId) ?? registriesList.isPending)),
      );

      return shown === null ? null : `${localized(field.label)} ${shown}`;
    })
    .filter((part): part is string => part !== null)
    .slice(0, 3);

  const { contract: contractFields, other } = splitContractFields(fields);

  // File Number (BusinessKey) і Version (версія шаблону) — службові, не HeaderFieldDef: значення
  // приходять з документа, рядок вставляється на своє місце за порядком Excel.
  const serviceValues: Partial<Record<ContractKey, string | undefined>> = {
    fileNumber: businessKey,
    version: templateVersion,
    template: templateCode,
  };
  const contract: readonly (readonly [ContractKey, DocumentHeaderField | null])[] =
    contractFields.length === 0
      ? []
      : [
          ...contractFields,
          ...(['fileNumber', 'template', 'version'] as const)
            .filter((key) => serviceValues[key] !== undefined && !contractFields.some(([k]) => k === key))
            .map((key) => [key, null] as const),
        ].sort((a, b) => contractRank(a[0]) - contractRank(b[0]));

  // jh1: the permit registry of a header permit field (a published permit type or a group), else `undefined`.
  const permitRegistryOf = (field: DocumentHeaderField): { code: string } | undefined =>
    field.dataType === 'Lookup' && field.lookupRegistryDefId !== null && field.lookupRegistryDefId !== undefined
      ? lookupRegistryCodes.find((registry) => registry.id === field.lookupRegistryDefId && registry.inProjectWindow)
      : undefined;

  const renderField = (field: DocumentHeaderField, key: ContractKey | null): JSX.Element => {
    // ✎ doc-head-a2: обгортка без власної розкладки (`display: contents`) — «Fill N required fields» знаходить поле за кодом.
    const input = (
      <div key={field.code} style={FieldBoxStyle} data-header-field-box={field.code}>
        {renderInput(field, key)}
      </div>
    );
    const permitRegistry = periodKey === undefined ? undefined : permitRegistryOf(field);
    if (periodKey === undefined || permitRegistry === undefined) return input;

    const saved = Number(cellText(field.value));

    return (
      <Stack key={field.code} gap="xs">
        {input}
        <HeaderPermitSection
          documentId={documentId}
          periodKey={periodKey}
          fieldCode={field.code}
          registryCode={permitRegistry.code}
          currentEntryId={cellText(field.value).length > 0 && Number.isFinite(saved) ? saved : null}
          canEdit={canEdit && dirty.length === 0}
        />
      </Stack>
    );
  };

  const renderInput = (field: DocumentHeaderField, key: ContractKey | null): JSX.Element => (
    <HeaderFieldInput
      key={field.code}
      field={field}
      labelText={key === null ? undefined : bilingualLabel(field)}
      value={key !== null && serviceValues[key] !== undefined ? serviceValues[key] : draft[field.code]}
      // Службові поля — readOnly без disabled: фокусуються й читаються з клавіатури.
      readOnly={isContractReadOnly(key) && field.dataType === 'String'}
      disabled={isContractReadOnly(key) ? field.dataType !== 'String' : !canEdit || save.isPending}
      onChange={(value) => setField(field.code, value)}
      onInvalidDate={(invalid) => markInvalidDate(field.code, invalid)}
      onBlur={() => markTouched(field.code)}
      error={
        field.isRequired &&
        !isContractReadOnly(key) &&
        isEmptyHeaderValue(draft[field.code]) &&
        (showRequiredErrors || touched.has(field.code))
          ? t('document.header.requiredError')
          : // Rule (h1): a refusal naming this field (e.g. the permit does not cover the months with data) — under it.
            (headerFieldRefusal(saveError, field.code) ?? undefined)
      }
      lookupEntries={
        field.lookupRegistryDefId === null || field.lookupRegistryDefId === undefined
          ? EmptyLookupEntries
          : (lookupEntriesByRegistryId.get(field.lookupRegistryDefId) ?? EmptyLookupEntries)
      }
      lookupPending={
        field.lookupRegistryDefId === null || field.lookupRegistryDefId === undefined
          ? false
          : registryAccess === 'pending' ||
            (lookupPendingByRegistryId.get(field.lookupRegistryDefId) ?? registriesList.isPending)
      }
      lookupDenied={lookupDenied(field)}
      units={units.data ?? null}
      unlistedLabels={
        field.lookupRegistryDefId === null || field.lookupRegistryDefId === undefined
          ? undefined
          : unlistedLabelsByRegistryId.get(field.lookupRegistryDefId)
      }
    />
  );

  const body = (
    <>

      {lookupError !== null && <ErrorAlert error={lookupError} onRetry={refetchLookups} />}
      {hasUnitFields && units.error !== null && (
        <ErrorAlert error={units.error} onRetry={() => void units.refetch()} />
      )}

      {contract.length > 0 && (
        <Stack gap="xs" data-testid="document-header-contract">
          <Title order={3} size="h5">{t('document.header.contract.title')}</Title>
          <SimpleGrid cols={{ base: 1, sm: 2 }} spacing="xs">
            {contract.map(([key, field]) =>
              field === null ? (
                <TextInput
                  key={key}
                  label={t(
                    key === 'version'
                      ? 'document.header.contract.version'
                      : key === 'template'
                        ? 'documents.template'
                        : 'document.header.contract.fileNumber',
                  )}
                  value={serviceValues[key] ?? ''}
                  readOnly
                  data-header-field={key}
                />
              ) : (
                renderField(field, key)
              ),
            )}
          </SimpleGrid>
        </Stack>
      )}

      {other.length > 0 && <Stack gap="xs">{other.map((field) => renderField(field, null))}</Stack>}

      {headerConflict.length > 0 && (
        <Alert color="statusWarning" title={t('document.header.conflictTitle')} data-testid="document-header-conflict">
          <Text size="sm">{t('document.header.conflictHint')}</Text>
          <List size="sm" my="xs">
            {headerConflict.map((item) => {
              const field = fields.find((candidate) => candidate.code === item.code);

              return (
                <List.Item key={item.code} data-header-conflict={item.code}>
                  {t('document.header.conflictItem', {
                    field: field === undefined ? item.code : localized(field.label),
                    yours: field === undefined ? '' : conflictValueText(field, item.mine),
                    value: field === undefined ? '' : conflictValueText(field, item.theirs),
                  })}
                </List.Item>
              );
            })}
          </List>
          <Group gap="xs">
            <Button size="xs" onClick={() => setHeaderConflict([])} data-testid="document-header-conflict-keep">
              {t('document.header.conflictKeepMine')}
            </Button>
            <Button
              size="xs"
              variant="default"
              onClick={() => {
                setDraft((current) => {
                  const next = { ...current };
                  for (const item of headerConflict) next[item.code] = item.theirs;
                  return next;
                });
                setHeaderConflict([]);
              }}
              data-testid="document-header-conflict-current"
            >
              {t('document.header.conflictUseCurrent')}
            </Button>
          </Group>
        </Alert>
      )}

      {canEdit && (
        <Group gap="xs">
          <Button
            disabled={dirty.length === 0 || invalidDates.size > 0 || headerConflict.length > 0}
            loading={save.isPending}
            onClick={() => save.mutate(dirtyPatch)}
          >
            {t('common.save')}
          </Button>

          {dirty.length > 0 && (
            <Button variant="default" disabled={save.isPending} onClick={resetDraft}>
              {t('common.cancel')}
            </Button>
          )}

          {/* B35 W-2: той самий статус-рядок перерахунку, що в сітці (`DocumentGrid`, `BE-05`). */}
          {recalc.outcome === 'running' && (
            <Text size="xs" c="dimmed" role="status" aria-live="polite" data-recalc-status="running">
              {t('grid.recalculating')}
            </Text>
          )}
          {recalc.outcome === 'succeeded' && recalc.finishedAt !== null && (
            <Text size="xs" c="dimmed" role="status" aria-live="polite" data-recalc-status="succeeded">
              {t('grid.recalculated', { time: recalc.finishedAt })}
            </Text>
          )}
          {recalc.outcome === 'failed' && (
            <Badge color="statusWarning" variant="light" role="alert" data-recalc-status="failed">
              {t('grid.recalcFailed')}
            </Badge>
          )}
        </Group>
      )}

      {saveError !== null && <ErrorAlert error={saveError} />}
    </>
  );

  if (!collapsible) {
    return (
      <Stack gap="xs" data-testid="document-header-panel">
        <Title order={2} size="h4">{t('document.header.title')}</Title>
        {body}
      </Stack>
    );
  }

  const toggle = (
    <Title order={2} size="h4">
      <UnstyledButton
        aria-expanded={expanded}
        aria-controls={bodyId}
        aria-disabled={mustStayOpen || undefined}
        onClick={() => {
          if (!mustStayOpen) setOpened((value) => !value);
        }}
        data-testid="document-header-toggle"
        style={{ display: 'inline-flex', alignItems: 'baseline', gap: 'var(--mantine-spacing-xs)', maxWidth: '100%' }}
      >
        <span aria-hidden="true" style={{ display: 'inline-block', width: '1em' }}>
          {expanded ? '▾' : '▸'}
        </span>
        <span>{t('document.header.title')}</span>
        {!expanded && summary.length > 0 && (
          <Text component="span" size="sm" c="dimmed" fw={400} truncate="end" data-testid="document-header-summary">
            {`· ${summary.join(' · ')}`}
          </Text>
        )}
      </UnstyledButton>
    </Title>
  );

  return (
    <Stack gap="xs" data-testid="document-header-panel" data-expanded={expanded}>
      {/* ⚠ Кнопка всередині заголовка (шаблон «акордеон»): читалка чує рівень
          заголовка й стан «згорнуто/розгорнуто». Під час `mustStayOpen`
          кнопка не згортає — `aria-disabled` і пояснення в підсумку. */}
      {toggleSlot === null ? toggle : createPortal(toggle, toggleSlot)}

      <Collapse in={expanded} id={bodyId}>
        <Stack gap="xs">{body}</Stack>
      </Collapse>
    </Stack>
  );
}

const contractRank = (key: ContractKey): number => ContractOrder.findIndex((entry) => entry.key === key);

/** Порожнє значення поля шапки: `null`, порожній текст. */
function isEmptyHeaderValue(value: unknown): boolean {
  return value === null || value === undefined || (typeof value === 'string' && value.trim().length === 0);
}

/**
 * Значення поля для підсумку згорнутої шапки (UI-16): людська назва запису
 * довідника й код одиниці, а не ідентифікатор; `null` — нічого показувати
 * (порожнє, прапорець без підпису).
 */
function headerSummaryValue(
  field: DocumentHeaderField,
  value: unknown,
  lookupEntries: readonly RegistryEntryDto[],
  units: readonly UnitRef[] | null,
  unlisted?: ReadonlyMap<number, string>,
  lookupDenied = false,
  lookupPending = false,
): string | null {
  if (isEmptyHeaderValue(value) || field.dataType === 'Bool') return null;

  if (field.dataType === 'Lookup' && lookupDenied) return t('document.header.lookupNoAccess');
  if (field.dataType === 'Lookup' && lookupPending) return t('document.header.lookupLoading');

  const id = typeof value === 'string' ? Number(value) : NaN;

  if (field.dataType === 'Lookup' && field.lookupRegistryDefId !== null && field.lookupRegistryDefId !== undefined) {
    return Number.isFinite(id) ? lookupCellDisplay(id, lookupEntries, unlisted) : null;
  }

  if (field.dataType === 'Unit') return Number.isFinite(id) ? unitCellDisplay(id, units ?? []) : null;

  return typeof value === 'string' || typeof value === 'number' ? String(value) : null;
}

/** Один рядок панелі: підпис поля й компонент вводу за `dataType`. */
function HeaderFieldInput({
  field,
  labelText,
  readOnly,
  value,
  disabled,
  onChange,
  onInvalidDate,
  onBlur,
  error,
  lookupEntries,
  lookupPending,
  lookupDenied = false,
  units,
  unlistedLabels,
}: {
  field: DocumentHeaderField;
  /** Підпис «EN — RU» секції Contract; без нього — локалізований підпис поля. */
  labelText?: string | undefined;
  /** Службове поле секції Contract: видно й фокусується, але не редагується. */
  readOnly?: boolean | undefined;
  value: unknown;
  disabled: boolean;
  onChange: (value: unknown) => void;
  /** A1-02: у полі дати набрано текст, що не є датою (`true`), або його виправили (`false`). */
  onInvalidDate: (invalid: boolean) => void;
  /** ✎ RC16-Z35: поле втратило фокус. */
  onBlur?: (() => void) | undefined;
  /** ✎ RC16-Z35: текст помилки під полем (`aria-invalid` + `aria-describedby` ставить Mantine). */
  error?: string | undefined;
  /** Записи довідника поля (лише для `dataType === 'Lookup'` із заданим `lookupRegistryDefId`). */
  lookupEntries: readonly RegistryEntryDto[];
  /** Чи довідник ЦЬОГО поля ще завантажується (окремий запит на довідник). */
  lookupPending: boolean;
  /** Без `Registry.View` назви записів недоступні: значення — нейтральний текст, без id і без запитів. */
  lookupDenied?: boolean;
  /** Перелік одиниць для полів `Unit`; `null` — ще не приїхав. */
  units: readonly UnitRef[] | null;
  /** PS-P2: підписи закритих записів довідника поля («назва (закрито)») — лише для показу обраного. */
  unlistedLabels?: ReadonlyMap<number, string> | undefined;
}): JSX.Element {
  const label = `${labelText ?? localized(field.label)}${field.isRequired ? ' *' : ''}`;

  if (field.dataType === 'Bool') {
    return (
      <Checkbox
        label={label}
        disabled={disabled}
        checked={value === true}
        indeterminate={value !== true && value !== false}
        onChange={(event) => onChange(event.currentTarget.checked)}
        data-header-field={field.code}
      />
    );
  }

  if (field.dataType === 'Date') {
    return (
      <Suspense fallback={null}>
        <DateInput
          label={label}
          clearable
          disabled={disabled}
          value={typeof value === 'string' ? parseDateOnly(value) : null}
          onChange={(next) => onChange(formatDateOnly(next))}
          onInvalidChange={onInvalidDate}
          // ⛔ Без `onBlur`: перерендер батька на blur скидає набраний нерозібраний текст (A1-02);
          // порожня обов'язкова дата підсвічується після Validate.
          error={error}
          data-header-field={field.code}
        />
      </Suspense>
    );
  }

  if (field.dataType === 'Unit') {
    // ⛔ `R-01`: одиниця — вибір зі списку за кодом, а не номер текстом.
    // Чернетка — рядок ідентифікатора, як і в `Lookup`; числом його робить
    // `coerce(raw, 'Unit')` при збереженні (`edits.ts`).
    const selectedId = typeof value === 'string' && value.trim().length > 0 ? Number(value) : null;
    const selectedIdValid = selectedId !== null && Number.isFinite(selectedId);
    const known = selectedIdValid && (units ?? []).some((unit) => unit.id === selectedId);
    const options = [
      ...(units ?? []).map((unit) => ({ value: String(unit.id), label: `${unit.code} · ${unit.dimensionCode}` })),
      // ⚠ Одиниця, якої в переліку немає, лишається видимою — дані є.
      ...(selectedIdValid && !known
        ? [{ value: String(selectedId), label: unitCellDisplay(selectedId, units ?? []) }]
        : []),
    ];

    return (
      <Select
        label={label}
        disabled={disabled || units === null}
        searchable
        clearable
        nothingFoundMessage={units === null ? t('grid.listLoading') : t('grid.listNothingFound')}
        data={options}
        value={selectedIdValid ? String(selectedId) : null}
        onChange={(next) => onChange(next ?? '')}
        onBlur={onBlur}
        error={error}
        data-header-field={field.code}
      />
    );
  }

  if (field.dataType === 'Lookup') {
    // ⛔ Захисний фолбек: контракт (`4f167396`) заповнює
    // `lookupRegistryDefId` для КОЖНОГО поля `Lookup`, але DTO лишає його
    // `null`-опційним — поле без довідника деградує до старого поводження
    // (сире число текстом), а не падає й не ховає дані.
    if (field.lookupRegistryDefId === null || field.lookupRegistryDefId === undefined) {
      return (
        <TextInput
          label={label}
          description={t('document.header.lookupHint')}
          disabled={disabled}
          value={typeof value === 'string' ? value : ''}
          onChange={(event) => onChange(event.currentTarget.value)}
          data-header-field={field.code}
        />
      );
    }

    if (lookupDenied) {
      // readOnly без disabled: фокусується й читається з клавіатури.
      return (
        <TextInput
          label={label}
          readOnly
          value={isEmptyHeaderValue(value) ? '' : t('document.header.lookupNoAccess')}
          data-header-field={field.code}
        />
      );
    }

    // ⚠ Чернетка Lookup-поля — той самий РЯДОК, що для Int/Decimal (`Draft`,
    // коментар угорі файлу): `effectiveValueOf` уже приводить його до числа
    // через `coerce(raw, 'Lookup')` при збереженні (`edits.ts`, той самий
    // приймач, що й `LookupCellEditor` шле в `PatchCells`). Тут лишається
    // лише перевести рядок ⇄ вибір `Select`.
    const selectedId = typeof value === 'string' && value.trim().length > 0 ? Number(value) : null;
    const selectedIdValid = selectedId !== null && Number.isFinite(selectedId);

    // ⛔ Той самий резолв, що `LookupCellEditor.ts` для комірки сітки: запис,
    // якого серед завантажених `entries` немає (видалили з довідника,
    // застарілий кеш), — фолбек на сирий ідентифікатор ТЕКСТОМ
    // (`lookupCellDisplay`, той самий фолбек, повторений тут), а не порожнеча
    // й не падіння. PS-P2: така опція `disabled` — показується як обране, але
    // для нового вибору недоступна. Mantine `Select` показує підпис лише для значення, яке Є
    // в `data` — тому такий запис і додається синтетичною опцією.
    const known = selectedIdValid && lookupEntries.some((entry) => entry.id === selectedId);
    const entryLabels = entryLabelsOf(lookupEntries);
    const options = [
      ...lookupEntries.map((entry) => ({ value: String(entry.id), label: entryLabels.get(entry.id) ?? entry.display })),
      ...(selectedIdValid && !known
        ? [{ value: String(selectedId), label: lookupCellDisplay(selectedId, lookupEntries, unlistedLabels), disabled: true }]
        : []),
    ];

    return (
      <Select
        label={label}
        disabled={disabled || lookupPending}
        searchable
        // ⛔ C1-04: довідник — до 50 тис. записів (`LookupEntriesStaleTimeMs`), а `Select` без межі малює ВСІ
        // пункти в DOM при відкритті. `limit` обрізає лише показане: пошук іде по всьому переліку
        // (той самий прийом, що пояс у `CreateProjectModal`).
        limit={LookupOptionsLimit}
        // ⛔ Обов'язкове поле не очищається ні хрестиком, ні повторним кліком по обраному; необов'язкове — обома.
        clearable={!field.isRequired}
        // ⛔ Повторний клік/Enter по обраному значенні його не знімає (ні обов'язкове, ні необов'язкове): очищення — лише хрестиком.
        allowDeselect={false}
        nothingFoundMessage={
          lookupPending ? t('document.header.lookupLoading') : t('document.header.lookupEmpty')
        }
        data={options}
        value={selectedIdValid ? String(selectedId) : null}
        // ⛔ Порожній вибір (X у `clearable`) — це «прибрати вибір», не
        // «нічого не сталося»: `onChange('')` таки викликається (той самий
        // аргумент, що в `LookupCellEditor.render`: `save(null)` на порожній
        // опції), інакше очистити раз обране поле стало б неможливим.
        onChange={(next) => onChange(next ?? '')}
        onBlur={onBlur}
        error={error}
        // ✎ RC16-Z35: довгий пункт (Location) не обрізається мовчки: у списку переноситься, у полі —
        // повний текст у підказці.
        title={options.find((option) => option.value === String(selectedId))?.label}
        renderOption={({ option }) => (
          <span title={option.label} style={{ whiteSpace: 'normal', overflowWrap: 'anywhere' }}>
            {option.label}
          </span>
        )}
        data-header-field={field.code}
      />
    );
  }

  return (
    <TextInput
      label={label}
      disabled={disabled}
      readOnly={readOnly}
      value={typeof value === 'string' ? value : ''}
      onChange={(event) => onChange(event.currentTarget.value)}
      onBlur={onBlur}
      error={error}
      data-header-field={field.code}
    />
  );
}
