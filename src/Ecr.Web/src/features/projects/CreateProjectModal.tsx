import { useEffect, useRef, useState, type JSX } from 'react';
import { Button, Group, Modal, MultiSelect, NumberInput, Select, TextInput } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { MeQueryKey } from '@/shared/session/useSession';
import { apiFetch } from '@/api/client';
import { templatesListQuery } from '@/features/templates/templateQueries';
import { versionsOfTemplatesQuery } from '@/features/templates/versionsOfTemplates';
import type {
  CreateProjectRequest,
  PeriodPolicyDto,
  ProjectIdResponse,
} from '@/api/types';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { LocalizedInput, hasAnyText, type LocalizedValue } from '@/shared/ui/LocalizedInput';
import { showApiError } from '@/shared/ui/notify';
import { StillNeeded } from '@/shared/ui/StillNeeded';
import { truncatedOption } from '@/shared/ui/truncatedOption';
import { t } from '@/shared/i18n';

/** Види періоду; значення збігаються з `PeriodKind` домену. */
const PeriodKinds = ['Monthly', 'Quarterly', 'Yearly', 'Custom'];

// ⚠ `timeZones` живе в `./timeZones` (D-132): `PeriodsPage` бере його
// статично, а сам діалог — лише лінивим чанком; ре-експорт лишає старий шлях.
export { timeZones } from './timeZones';
import { timeZones } from './timeZones';

/**
 * Тіло запиту на створення проєкту.
 *
 * ⛔ Винесене з компонента ОКРЕМОЮ функцією навмисно. Дефект `A7-56` жив
 * саме тут: у тілі не було ані `templateVersionId`, ані `periodPolicyId`, і
 * сервер відхиляв кожну спробу (`ECR-TMPL-0404`). Перевірити це рендером
 * Mantine у jsdom можна, але один такий тест іде понад дві хвилини — тобто
 * його вимкнуть. Чиста функція перевіряється за мілісекунди й пильнує рівно
 * те, що ламалося: **склад тіла**.
 *
 * ⚠ Числа перетворюються ТУТ. `Select` віддає рядок, а сервер чекає `int`:
 * `"42"` у полі `templateVersionId` дало б `400` ще до обробника.
 */
export function createProjectBody(form: {
  code: string;
  name: LocalizedValue;
  periodKind: string;
  timeZoneId: string;
  versionId: string | null;
  policyId: string | null;
  customPeriodCount?: number | null;
  /** ✎ B74 P4 (D-576): версії ДОДАТКОВИХ шаблонів проєкту «рік · об'єкт»; основний — `versionId`. */
  extraVersionIds?: readonly string[] | undefined;
}): CreateProjectRequest {
  // ⚠ Основна версія серед додаткових — повтор шаблону (`422 duplicateTemplate`); відкидається тут.
  const extras = (form.extraVersionIds ?? []).filter((id) => id !== form.versionId);

  return {
    // ✎ B74 P4: кілька шаблонів — `templateVersionIds`, ПЕРША — основна (та сама, що й `templateVersionId`); без
    // додаткових поле не надсилається зовсім — тіло одношаблонного проєкту не змінюється.
    ...(extras.length > 0 ? { templateVersionIds: [Number(form.versionId), ...extras.map(Number)] } : {}),
    code: form.code.trim(),
    nameL10n: form.name,
    periodKind: form.periodKind,

    // ⚠ Часовий пояс — ПРОЄКТУ, а не сервера і не браузера: межі періоду
    // рахуються в ньому (`D-6`). Сервер у Європі не має вирішувати, коли
    // закінчився місяць на місці видобутку — і браузер конфігуратора теж.
    timeZoneId: form.timeZoneId,
    templateVersionId: Number(form.versionId),
    periodPolicyId: Number(form.policyId),
    // ✎ no-hardcode PR6: «не джерело даних» (проєкт золотих тестів) ставить лише збирач HSE400; з екрана — звичайний проєкт.
    excludeFromSources: false,

    // ⛔ T6/#36: надсилається лише для `Custom` — для решти періодичностей
    // кількість визначає сам вид, і поле лишається `null`, а не нулем чи
    // старим значенням із попереднього вибору `Custom` у тій самій формі.
    customPeriodCount: form.periodKind === 'Custom' ? (form.customPeriodCount ?? null) : null,
  };
}

/**
 * Версія шаблону за замовчуванням — остання ОПУБЛІКОВАНА (`ФВ-1.2`).
 *
 * ⚠ Це лише початкове значення форми: проєкт фіксує версію, слідування за
 * новими версіями немає, перенос — явним migrate-version. «Остання» — за
 * `publishedAt` (за рівності чи відсутності дати — більший `id`); непубліковані
 * ігноруються. Порожній перелік → `null`.
 */
export function latestPublishedVersionId(
  versions: ReadonlyArray<{ id: number; status: string; publishedAt: string | null }>,
): string | null {
  let best: { id: number; at: number } | null = null;
  for (const version of versions) {
    if (version.status !== 'Published') continue;
    const parsed = version.publishedAt === null ? Number.NaN : Date.parse(version.publishedAt);
    const at = Number.isNaN(parsed) ? Number.NEGATIVE_INFINITY : parsed;
    if (best === null || at > best.at || (at === best.at && version.id > best.id)) {
      best = { id: version.id, at };
    }
  }
  return best === null ? null : String(best.id);
}

/** Опублікована версія шаблону як пункт вибору — з шаблоном, якому вона належить. */
export interface TemplateVersionOption {
  readonly value: string;
  readonly label: string;
  readonly templateId: number;
}

/**
 * ✎ B74 P4 (D-576): що пропонувати в «Project templates» (додаткові шаблони) і що з уже обраного лишається чинним.
 *
 * ⛔ Кожен шаблон у проєкті — ОДИН раз (`422 ECR-TMPL-0422 duplicateTemplate`): шаблон основної версії не
 * пропонується, а з версій уже обраного додаткового шаблону лишається лише обрана. Обраний додатковий, чий шаблон
 * став основним, випадає з `chosen` — інакше форма надіслала б запит, який гарантовано відмовлять.
 */
export function extraTemplateChoices(
  options: readonly TemplateVersionOption[],
  primaryVersionId: string | null,
  extraVersionIds: readonly string[],
): { available: TemplateVersionOption[]; chosen: string[] } {
  const templateOf = new Map(options.map((option) => [option.value, option.templateId]));
  const primaryTemplateId = primaryVersionId === null ? undefined : templateOf.get(primaryVersionId);

  const chosen: string[] = [];
  const chosenTemplates = new Set<number>();
  for (const id of extraVersionIds) {
    const templateId = templateOf.get(id);
    if (templateId === undefined || templateId === primaryTemplateId || chosenTemplates.has(templateId)) continue;
    chosen.push(id);
    chosenTemplates.add(templateId);
  }

  const available = options.filter(
    (option) =>
      option.templateId !== primaryTemplateId &&
      (chosen.includes(option.value) || !chosenTemplates.has(option.templateId)),
  );

  return { available, chosen };
}

/** Поле форми створення проєкту, якого може бракувати для надсилання. */
type MissingProjectField = 'code' | 'name' | 'timeZone' | 'version' | 'policy' | 'customPeriodCount';

/** Ключ напису для кожного бракуючого поля — той самий, що й у `label` полів нижче. */
export const ProjectFieldLabelKey: Record<MissingProjectField, string> = {
  code: 'periods.code',
  name: 'periods.name',
  timeZone: 'periods.timeZone',
  version: 'periods.templateVersion',
  policy: 'periods.policy',
  customPeriodCount: 'periods.customCount',
};

/**
 * Чого формі бракує, щоб її можна було надіслати.
 *
 * ⛔ Винесене ОКРЕМОЮ чистою функцією з тієї ж причини, що й
 * {@link createProjectBody} (`D1-12`): рендер Mantine у jsdom для цієї форми
 * йде понад дві хвилини, тобто такий тест вимкнули б. Перевіряти ж тут є що —
 * пояс став обов'язковим, і саме забутий пункт у цьому переліку дозволив би
 * надіслати форму без нього.
 *
 * ⚠ `timeZoneId === null` означає «не обрано». Порожній рядок сюди не
 * потрапляє: `Select` віддає або значення зі списку, або `null`.
 *
 * ⛔ Q-298: раніше існував лише `boolean` (`createProjectIncomplete` нижче) —
 * кнопка ставала `disabled` без жодного пояснення, ЯКЕ саме поле ще
 * порожнє. Перелік бракуючих полів рахується тут же, чистою функцією, без
 * рендеру Mantine в jsdom — той самий підхід, яким варто було б колись
 * замінити й голий `disabled={...}` у `CreateDocumentModal.tsx`.
 */
export function createProjectMissingFields(form: {
  code: string;
  name: LocalizedValue;
  timeZoneId: string | null;
  versionId: string | null;
  policyId: string | null;
  periodKind?: string;
  customPeriodCount?: number | null;
}): MissingProjectField[] {
  const missing: MissingProjectField[] = [];

  if (form.code.trim().length === 0) missing.push('code');
  if (!hasAnyText(form.name)) missing.push('name');
  if (form.timeZoneId === null) missing.push('timeZone');
  if (form.versionId === null) missing.push('version');
  if (form.policyId === null) missing.push('policy');

  // ⛔ T6/#36: `Custom` без кількості надсилає `customPeriodCount: null`,
  // і сервер відхиляє це як `0` поза межами `1..12` (`ECR-PRD-4224`) —
  // краще не давати надіслати запит, який гарантовано відмовлять.
  if (form.periodKind === 'Custom' && !(form.customPeriodCount && form.customPeriodCount > 0)) {
    missing.push('customPeriodCount');
  }

  return missing;
}

/**
 * Чи готова форма до надсилання.
 *
 * ⚠ Тонка обгортка над {@link createProjectMissingFields}: наявні виклики й
 * тести очікують `boolean`, а компонент додатково показує САМ перелік
 * (`missingFields` нижче) як підказку біля кнопки — дві різні обіцянки з
 * однієї перевірки, а не дублювання логіки.
 */
export function createProjectIncomplete(form: {
  code: string;
  name: LocalizedValue;
  timeZoneId: string | null;
  versionId: string | null;
  policyId: string | null;
  periodKind?: string;
  customPeriodCount?: number | null;
}): boolean {
  return createProjectMissingFields(form).length > 0;
}

/**
 * Створення проєкту (`ФВ-1.1`, `D-5`).
 *
 * ⛔ Форма винесена зі сторінки не заради стислості. `A7-56`: вона надсилала
 * запит **без версії шаблону і без політики періодів**, а сервер відхиляє
 * створення без них (`ECR-TMPL-0404`, `ECR-PRD-0422`). Тобто перший крок
 * роботи із системою не працював із інтерфейсу жодного разу, а сторож «кожна
 * дія сервера має споживача» був зелений: споживач був, просто ніколи не
 * спрацьовував. Окремий компонент дає цій формі власний тест, який дивиться
 * на **тіло запиту**, а не на те, що форма відкрилася.
 *
 * ⚠ Проєкт створюється ЧЕРНЕТКОЮ: періоди лишаються закритими, доки його не
 * активують. Це не зайвий крок — календар будується з рішень, які доти ще
 * можна виправити без сліду в аудиті.
 */
export function CreateProjectModal({
  opened,
  onClose,
  onCreated,
}: {
  opened: boolean;
  onClose: () => void;
  onCreated: (projectId: number) => void | Promise<void>;
}): JSX.Element {
  const [code, setCode] = useState('');
  const [name, setName] = useState<LocalizedValue>({});
  const [periodKind, setPeriodKind] = useState('Monthly');

  // ⛔ Поле починається ПОРОЖНІМ (директива ПК-1 №06 §3 скасувала `D1-09`).
  // Тут стояв пояс браузера як початкове значення — і це та сама мовчазна
  // підстановка, тільки на крок пізніше: форму можна було надіслати, жодного
  // разу не глянувши на поле, і пояс конфігуратора ставав ВІЧНОЮ властивістю
  // проєкту (`ФВ-1.1a`). Конфігуратор сидить, скажімо, в Києві (+02:00/+03:00),
  // майданчик — в Атирау (+05:00): кожен період закривався б на 2–3 години
  // пізніше, ніж чекають на місці, і помітили б це за скаргою «не встиг подати».
  const [timeZoneId, setTimeZoneId] = useState<string | null>(null);
  const [versionId, setVersionId] = useState<string | null>(null);
  const [policyId, setPolicyId] = useState<string | null>(null);

  // T6/#36: скільки періодів у Custom-проєкті; сенс має лише при
  // `periodKind === 'Custom'` — для решти вид сам визначає кількість.
  const [customPeriodCount, setCustomPeriodCount] = useState<number | null>(null);

  // ⛔ PSS-19c: усі шаблони й усі їхні версії, а не перші 100 мовчки (`templateQueries.ts`).
  const templates = useQuery({ ...templatesListQuery, enabled: opened });

  // ⛔ Q-274: `GET /api/v1/templates/{id}/versions` — курсорний ендпоінт
  // (Q-225), відповідь `{items, nextCursor, totalCount}`, а не голий масив.
  // Тут стояв тип `TemplateVersionSummary[]`, тож `.data` при пагінованій
  // відповіді був ОБ'ЄКТОМ, не `undefined` — `?? []` не рятував, і
  // `.filter` нижче падав на кожному відкритті цієї форми (`ECR-WEB-8662`).
  // Тепер — `versionsOfTemplatesQuery`: повний перелік версій кожного шаблону (`templateVersionsQuery`), але
  // не більше чотирьох запитів одночасно (рецензія L10, L5) — а не по запиту на шаблон в одну мить.
  const queryClient = useQueryClient();
  const templateItems = templates.data?.items ?? [];
  const versionsOfAll = useQuery({
    ...versionsOfTemplatesQuery(queryClient, templateItems.map((template) => template.id)),
    enabled: opened && templateItems.length > 0,
  });

  const policies = useQuery({
    queryKey: ['period-policies'],
    queryFn: () => apiFetch<PeriodPolicyDto[]>('/api/v1/projects/period-policies'),
    enabled: opened,
  });

  /** Опубліковані версії всіх шаблонів, підписані кодом шаблону. */
  const publishedVersions: TemplateVersionOption[] = templateItems.flatMap((template, index) =>
    (versionsOfAll.data?.[index]?.items ?? [])
      .filter((version) => version.status === 'Published')
      .map((version) => ({
        value: String(version.id),
        label: `${template.code} · ${version.version}`,
        templateId: template.id,
      })),
  );

  // ✎ B74 P4 (D-576): додаткові шаблони проєкту «рік · об'єкт»; основний — поле версії вище.
  const [extraVersionIds, setExtraVersionIds] = useState<string[]>([]);
  const extras = extraTemplateChoices(publishedVersions, versionId, extraVersionIds);

  // Початкове значення — остання опублікована версія; щойно людина сама
  // торкнулася поля (чи вже отримала значення), форма його більше не чіпає.
  const versionTouched = useRef(false);
  const defaultVersionId = latestPublishedVersionId(
    (versionsOfAll.data ?? []).flatMap((page) => page.items),
  );
  useEffect(() => {
    if (!versionTouched.current && defaultVersionId !== null) setVersionId(defaultVersionId);
  }, [defaultVersionId]);

  const create = useMutation({
    mutationFn: () =>
      apiFetch<ProjectIdResponse>('/api/v1/projects', {
        method: 'POST',
        body: JSON.stringify(
          // `timeZoneId` тут уже не `null`: кнопка недоступна, доки пояс не
          // обрано (`incomplete` нижче).
          createProjectBody({
            code, name, periodKind, timeZoneId: timeZoneId ?? '', versionId, policyId, customPeriodCount,
            extraVersionIds: extras.chosen,
          }),
        ),
      }),
    onSuccess: async (result) => {
      setCode('');
      setName({});
      setTimeZoneId(null);
      setVersionId(null);
      setExtraVersionIds([]);
      versionTouched.current = false;
      setPolicyId(null);
      setCustomPeriodCount(null);
      // ⚠ fx-activate-after-clone: грант на новий проєкт — лише з /me (staleTime 30 с).
      await queryClient.invalidateQueries({ queryKey: MeQueryKey });
      onClose();
      await onCreated(result.projectId);
    },
    onError: showApiError,
  });

  // ⛔ Пояс у переліку обов'язкових. Без нього форму можна було надіслати
  // (браузерне значення підставлялося саме), і сервер приймав її — з чужим
  // поясом, який після відкриття першого періоду вже не змінити (`ФВ-1.1a`).
  //
  // ⛔ Q-298: раніше тут одразу рахувався `boolean`, і кнопка ставала
  // `disabled` без жодного пояснення, чого саме бракує (той самий пробіл
  // UX, що й `CreateDocumentModal.tsx` до свого фіксу). Перелік бракуючих
  // полів рахується один раз і використовується двічі: для `incomplete` і
  // для підказки біля кнопки нижче.
  const missingFields = createProjectMissingFields({
    code, name, timeZoneId, versionId, policyId, periodKind, customPeriodCount,
  });
  const incomplete = missingFields.length > 0;

  /*
   * ⛔ Обидва обов'язкові переліки — версія шаблону й політика періодів —
   * збиралися через `?? []`, тобто при відмові сервера ставали ПОРОЖНІМИ і
   * мовчали. А підказка нижче (`StillNeeded`) сумлінно перелічувала їх
   * як «ще не заповнено».
   *
   * ⚠ Наслідок не «людина не зрозуміла»: конфігуратор читає порожній перелік
   * як «опублікованих версій шаблону ще немає» чи «політик не заведено» — і
   * йде створювати ЩЕ ОДНУ версію шаблону або ЩЕ ОДНУ політику. Відмова запиту
   * штовхає його робити зайву, а потім дублюючу конфігурацію, яку хтось
   * прибиратиме.
   *
   * ⚠ Версії — один запит `versionsOfAll` (пул по шаблонах); береться ПЕРША
   * відмова з усіх трьох джерел. Три банери поруч розповідали б про
   * влаштування клієнта замість того, що сталося.
   */
  const loadError =
    templates.error ??
    policies.error ??
    versionsOfAll.error ??
    null;

  const refetchSources = (): void => {
    void templates.refetch();
    void policies.refetch();
    void versionsOfAll.refetch();
  };

  return (
    <Modal opened={opened} onClose={onClose} title={t('periods.create')}>
      {/*
       * ⛔ Перед полями, а не після: людина має побачити причину ДО того, як
       * почне гадати, чому переліки порожні. Решта форми лишається робочою —
       * код, назву й пояс заповнити можна, а кнопка й так заблокована, бо
       * обов'язкові поля не обрані.
       */}
      {loadError !== null && <ErrorAlert error={loadError} onRetry={refetchSources} />}

      {/*
       * ⛔ U-13: кожне поле, яке може з'явитися в рядку «Still needed» нижче,
       * позначене `required` — тобто зірочкою. Раніше її мав лише пояс, а
       * рядок унизу перелічував п'ять незаповнених: форма казала одне
       * позначкою і інше текстом. Вид періоду теж позначений, хоч і не може
       * бути порожнім: він обов'язковий так само, просто має початкове
       * значення, і поле без зірочки серед позначених читалося б як
       * необов'язкове.
       */}
      <TextInput
        required
        label={t('periods.code')}
        description={t('periods.codeHint')}
        value={code}
        onChange={(event) => setCode(event.currentTarget.value)}
        data-autofocus
      />

      <LocalizedInput required label={t('periods.name')} value={name} onChange={setName} />

      {/* ⛔ Вид періоду задається при створенні і потім визначає весь
          календар: у квартальному проєкті `Sequence` іде від 1 до 4, і
          змінити це згодом означало б переписати ключі всіх даних. */}
      <Select
        mt="sm"
        required
        label={t('periods.kind')}
        description={t('periods.kindHint')}
        data={PeriodKinds}
        value={periodKind}
        onChange={(value) => setPeriodKind(value ?? 'Monthly')}
        allowDeselect={false}
      />

      {/* ⛔ T6/#36: без цього поля `PeriodKind.Custom` був недосяжний через
          API — домен розумів його, а форма не мала звідки взяти кількість
          періодів, тож запит завжди йшов би з нею відсутньою. Видиме лише
          для `Custom`: для решти видів кількість визначає сам вид. */}
      {periodKind === 'Custom' && (
        <NumberInput
          mt="sm"
          required
          label={t('periods.customCount')}
          description={t('periods.customCountHint')}
          min={1}
          max={12}
          value={customPeriodCount ?? ''}
          onChange={(value) => setCustomPeriodCount(typeof value === 'number' ? value : null)}
        />
      )}

      {/* ⛔ Пояс ВИДИМИЙ, ОБОВ'ЯЗКОВИЙ і без початкового значення (директива
          ПК-1 №06 §3). Спершу він надсилався мовчки з браузера, потім браузер
          лише підставляв початкове значення — обидва варіанти дозволяли
          створити проєкт, жодного разу не подивившись на поле. Помилку тут не
          виправити після відкриття першого періоду (`ФВ-1.1a`). */}
      <Select
        mt="sm"
        required
        searchable
        // ⚠ Поясів близько шестисот. Без межі список малюється весь: пошук
        // лишається по ВСЬОМУ переліку, обрізається лише показане.
        limit={50}
        label={t('periods.timeZone')}
        description={t('periods.timeZoneHint')}
        data={timeZones()}
        value={timeZoneId}
        onChange={setTimeZoneId}
      />

      {/* ⚠ Лише ОПУБЛІКОВАНІ версії: чернетка не має ані замороженої
          структури, ані гарантії, що комірки знайдуть свої описи. */}
      <Select
        mt="sm"
        required
        label={t('periods.templateVersion')}
        description={t('periods.templateVersionHint')}
        data={[...publishedVersions, ...truncatedOption(templates.data)]}
        value={versionId}
        onChange={(value) => {
          versionTouched.current = true;
          setVersionId(value);
        }}
      />

      {/* ✎ B74 P4 (D-576, рішення людини 13.11): проєкт «рік · об'єкт» — документи кількох шаблонів. Основний —
          поле вище (перший у `templateVersionIds`); тут — решта, по одній версії на шаблон. Необов'язкове: шаблони
          можна додати й пізніше, у налаштуваннях проєкту. */}
      <MultiSelect
        mt="sm"
        searchable
        label={t('projects.create.templates')}
        description={t('projects.create.templatesHint')}
        data={extras.available.map(({ value, label }) => ({ value, label }))}
        value={extras.chosen}
        onChange={setExtraVersionIds}
        disabled={versionId === null}
      />

      <Select
        mt="sm"
        required
        label={t('periods.policy')}
        description={t('periods.policyHint')}
        data={(policies.data ?? []).map((policy) => ({
          value: String(policy.id),
          label: `${policy.code} · +${policy.graceOffsetDays}/${policy.hardCloseOffsetDays}`,
        }))}
        value={policyId}
        onChange={setPolicyId}
      />

      {/* ⛔ Q-298: раніше кнопка була просто `disabled` без жодного
          пояснення, чого саме бракує: користувач бачив непрацездатну кнопку
          і мав сам здогадатися, яке поле ще заповнити. `CreateDocumentModal.tsx`
          має той самий дефект (`disabled={...}` без підказки) — цей фікс
          його поки не зачіпає, лише документує ту саму форму рішення на
          майбутнє.
          ⚠ U-18: рядок тепер спільний (`StillNeeded`) — той самий, що й у
          «New registry». */}
      <StillNeeded fields={missingFields.map((field) => t(ProjectFieldLabelKey[field]))} />

      <Group justify="flex-end" mt="md">
        <Button variant="default" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        <Button
          disabled={incomplete}
          loading={create.isPending}
          onClick={() => {
            // ⛔ B149 (KIT §6.9): `ProjectsPage` тримає діалог змонтованим, закриття форму не скидає — кнопка закритого
            // `Modal` (~200 мс у DOM) заводила проєкт уже після «Cancel».
            if (!opened || create.isPending) return;
            create.mutate();
          }}
        >
          {t('common.save')}
        </Button>
      </Group>
    </Modal>
  );
}
