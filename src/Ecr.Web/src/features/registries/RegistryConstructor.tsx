import type { JSX } from 'react';
import {
  Badge,
  Button,
  Checkbox,
  Group,
  Select,
  Stack,
  Table,
  Text,
  TextInput,
  Title,
} from '@mantine/core';
import type {
  RegistryDefinitionDto,
  RegistryHistoryEntryDto,
} from '@/api/types';
import {
  RuleKinds,
  Severities,
  isComplete,
  isFieldComplete,
  type LevelEdits,
  type LinkEdits,
  type FieldDraft,
  type RuleDraft,
} from './definition';
import { localized } from '@/shared/i18n/localized';
import { Timestamp } from '@/shared/ui/Timestamp';
import { t } from '@/shared/i18n';
import { useListFocus } from '@/shared/a11y/focus';
import { RegistryFieldForm } from './RegistryFieldForm';
import './registryConstructor.css';

/**
 * Поля довідника (`ФВ-8.3`, `ФВ-8.12`).
 *
 * ⛔ НАЯВНІ поля показуються, а не правляться, і це рішення (`D2-202`). Код,
 * тип і ключовість наявного поля перетлумачують уже збережені значення: код —
 * те, чим на поле посилаються вирази і мапінг; тип — те, як читається колонка
 * `dic.RegistryValue`; ключовість входить у бізнес-ключ запису. Форма, яка
 * дає їх змінити, обіцяє те, чого сервер не робить (`SaveRegistryDefinitionHandler.ApplyFields`
 * відхиляє розбіжність коду й типу для наявного `id` окремим повідомленням).
 *
 * ⚠ ДОДАВАННЯ нового поля — інша дія, і D2-202 її не забороняє: сервер уже
 * розрізняє «нове» від «правки наявного» за `id === null`
 * (`RegistryFieldSaveDto`), рівно як і для правил нижче. До цього фіксу
 * інтерфейс просто не мав кнопки, що ним скористалася б — довідник, заведений
 * через `/admin/registries`, не міг отримати жодного поля, а без ключового
 * поля сервер відмовляє зберегти будь-яку зміну опису взагалі
 * (`ECR-REG-0422`, «залишився б без жодного ключового поля»).
 *
 * ⚠ Ознака «ключове» показана явно: саме за ключовими полями звужується
 * доступ (`RoleAssignment.ScopeJson`), і адміністратор, який не бачить, які
 * поля ключові, не може пояснити, чому область прав виглядає саме так.
 */
export function RegistryFields({
  definition,
  canEdit,
  newFields,
  registryOptions,
  unitOptions = [],
  entryCount = null,
  levelOptions = [],
  levelEdits = {},
  onChangeLevel,
  onAddField,
  onChangeField,
  onRemoveField,
}: {
  readonly definition: RegistryDefinitionDto;
  readonly canEdit: boolean;

  /** Нові поля, додані в цьому сеансі — ще не збережені (`FieldDraft`). */
  readonly newFields: readonly FieldDraft[];

  /** Довідники для вибору цілі поля типу `Lookup` — код і назва. */
  readonly registryOptions: readonly { value: string; label: string }[];

  /** Одиниці виміру (`GET /api/v1/units`) для поля `Int`/`Decimal` і для підпису наявних полів. */
  readonly unitOptions?: readonly { value: string; label: string }[];

  /**
   * Скільки записів у довіднику (`RegistryDefDto.entryCount`); `0` — нове поле може бути обов'язковим,
   * `null`/невідомо — ні (сервер відхиляє обов'язкове нове поле, коли записи є).
   */
  readonly entryCount?: number | null;
  /** Рівні ієрархічного довідника (код і назва); порожньо - довідник плаский: колонки й вибору рівня немає. */
  readonly levelOptions?: readonly { value: string; label: string }[];
  /** Правки рівня наявних полів, ще не збережені. */
  readonly levelEdits?: LevelEdits;
  readonly onChangeLevel?: (fieldId: number, levelCode: string) => void;
  readonly onAddField: () => void;
  readonly onChangeField: (index: number, field: FieldDraft) => void;
  readonly onRemoveField: (index: number) => void;
}): JSX.Element {
  const focus = useListFocus(newFields.length);
  const mayBeRequired = entryCount === 0;
  const hasLevels = levelOptions.length > 0;

  // ⚠ Ціль посилання й одиниця показуються назвою, а не числовим ідентифікатором: число нічого не
  // каже тому, хто не тримає в голові таблицю довідників. Перелік ще їде — лишається число.
  const nameOf = (options: readonly { value: string; label: string }[], id: number | null): string =>
    id === null ? '—' : (options.find((option) => option.value === String(id))?.label ?? String(id));

  return (
    <Stack gap="xs" ref={focus.container}>
      <Group justify="space-between" align="center">
        <Title order={2} size="h5">
          {t('registries.tabFields')}
        </Title>

        {/* ⛔ Це і є фікс: до нього на всій сторінці конструктора не було
            жодного контролю, що додавав поле, — на відміну від сусідньої
            вкладки `RegistryRules`, у якої «Додати правило» працює навіть
            при нулі правил. */}
        {canEdit && (
          <Button
            ref={focus.addButton}
            variant="default"
            onClick={() => {
              focus.added();
              onAddField();
            }}
          >
            {t('registries.addField')}
          </Button>
        )}
      </Group>

      {/* Вступ «що таке поле» потрібен лише порожньому довіднику; далі він лише займає місце. */}
      {definition.fields.length === 0 && (
        <Text size="xs" c="dimmed">
          {t('registries.fieldForm.intro')}
        </Text>
      )}

      <Table striped highlightOnHover className="ecr-registry-table">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('registries.code')}</Table.Th>
            <Table.Th>{t('registries.name')}</Table.Th>
            <Table.Th>{t('registries.dataType')}</Table.Th>
            <Table.Th>{t('registries.required')}</Table.Th>
            <Table.Th>{t('registries.keyField')}</Table.Th>
            <Table.Th>{t('registries.lookup')}</Table.Th>
            <Table.Th>{t('registries.unit')}</Table.Th>
            {hasLevels && <Table.Th>{t('registries.fieldForm.level')}</Table.Th>}
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {/* ⚠ Без цього рядка довідник без полів — це голі заголовки таблиці,
              що читаються як «ще вантажиться». */}
          {definition.fields.length === 0 && newFields.length === 0 && (
            <Table.Tr data-registry-fields-empty="">
              <Table.Td colSpan={hasLevels ? 8 : 7}>
                <Text size="sm" c="dimmed">
                  {t('registries.noFields')}
                </Text>
              </Table.Td>
            </Table.Tr>
          )}
          {definition.fields.map((field) => (
            <Table.Tr key={field.id}>
              <Table.Td>{field.code}</Table.Td>
              <Table.Td>{localized(field.nameL10n)}</Table.Td>
              <Table.Td>{field.dataType}</Table.Td>
              <Table.Td>{field.isRequired ? t('registries.yes') : '—'}</Table.Td>
              <Table.Td>{field.isScopeField ? t('registries.yes') : '—'}</Table.Td>
              <Table.Td>{nameOf(registryOptions, field.lookupRegistryDefId)}</Table.Td>
              <Table.Td>{nameOf(unitOptions, field.unitId)}</Table.Td>
              {hasLevels && (
                <Table.Td>
                  {canEdit && onChangeLevel !== undefined ? (
                    <Select
                      allowDeselect={false}
                      size="xs"
                      aria-label={t('registries.fieldLevelFor', { field: field.code })}
                      value={field.id in levelEdits ? (levelEdits[field.id] ?? '') : (field.levelCode ?? '')}
                      data={[{ value: '', label: t('registries.fieldForm.levelAll') }, ...levelOptions]}
                      onChange={(next) => { if (next !== null) onChangeLevel(field.id, next); }}
                    />
                  ) : (
                    (levelOptions.find((option) => option.value === field.levelCode)?.label ?? t('registries.fieldForm.levelAll'))
                  )}
                </Table.Td>
              )}
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>

      {/* ⚠ Лише НОВІ поля — форма редагована. Наявне поле в таблиці вище лишається текстом, не
          інпутом: D2-202 стосується саме їх. */}
      {newFields.map((draft, index) => (
        <RegistryFieldForm
          key={`new-${index}`}
          definition={definition}
          draft={draft}
          index={index}
          otherNew={newFields}
          canEdit={canEdit}
          mayBeRequired={mayBeRequired}
          registryOptions={registryOptions}
          unitOptions={unitOptions}
          levelOptions={levelOptions}
          onChange={(field) => onChangeField(index, field)}
          onRemove={() => {
            focus.removed();
            onRemoveField(index);
          }}
        />
      ))}

      {newFields.some((draft) => !isFieldComplete(draft, mayBeRequired)) && (
        <Text size="xs" c="dimmed">
          {t('registries.fieldIncomplete')}
        </Text>
      )}
    </Stack>
  );
}

/**
 * Зв'язки довідника (`ФВ-8.4`).
 *
 * ⚠ Зв'язки **обчислені**, а не оголошені: таблиці `cfg.RegistryRelationDef`
 * у схемі немає (`Q-027`). Тому підпис говорить про те, що є в даних, а не
 * про те, що хтось задумав: `Association` із нулем зв'язків тут не з'явиться
 * взагалі, і це чесніше за порожній рядок «налаштовано, але не заповнено».
 */
export function RegistryRelations({
  definition,
  canEdit = false,
  registryOptions = [],
  linkEdits = {},
  onChangeLink,
}: {
  readonly definition: RegistryDefinitionDto;
  /** ФВ-8.12: чи можна міняти ціль посилання (`Registry.EditDefinition`). */
  readonly canEdit?: boolean;
  readonly registryOptions?: readonly { readonly value: string; readonly label: string }[];
  readonly linkEdits?: LinkEdits;
  readonly onChangeLink?: (fieldId: number, target: number | null) => void;
}): JSX.Element {
  // ФВ-8.12 (ent5 P3-6): не-ключові поля `Lookup` БЕЗ цілі зв'язку не мають — їх немає в
  // `relations`, а значить, після «зняти зв'язок» і збереження повернути ціль було б ніде.
  const unlinked = definition.fields.filter(
    (f) => f.dataType === 'Lookup' && f.lookupRegistryDefId === null && !f.isScopeField
      && !definition.relations.some((r) => r.fieldCode === f.code),
  );

  if (definition.relations.length === 0 && unlinked.length === 0 && Object.keys(linkEdits).length === 0) {
    return (
      <Stack gap="xs">
        <Title order={2} size="h5">
          {t('registries.tabRelations')}
        </Title>
        <Text c="dimmed">{t('registries.noRelations')}</Text>
        {/* ⚠ Власної кнопки «додати зв'язок» немає навмисно: зв'язок — наслідок поля типу
            `Lookup`. Без цього рядка порожня вкладка читалась як «функцію не доробили». */}
        <Text size="xs" c="dimmed">
          {t('registries.tabHint.relationsEmpty')}
        </Text>
      </Stack>
    );
  }

  return (
    <Stack gap="xs">
      <Title order={2} size="h5">
        {t('registries.tabRelations')}
      </Title>
      <Text size="xs" c="dimmed">
        {t('registries.relationsHint')}
      </Text>
      {canEdit && (
        <Text size="xs" c="dimmed">
          {t('registries.relationsEditHint')}
        </Text>
      )}

      <Table striped highlightOnHover className="ecr-registry-table">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('registries.relationKind')}</Table.Th>
            <Table.Th>{t('registries.field')}</Table.Th>
            <Table.Th>{t('registries.target')}</Table.Th>
            <Table.Th>{t('registries.links')}</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {definition.relations.map((relation) => (
            <Table.Tr key={`${relation.kind}:${relation.fieldCode ?? relation.linkKind ?? ''}`}>
              <Table.Td>
                <Badge variant="light">{relation.kind}</Badge>
              </Table.Td>
              <Table.Td>{relation.fieldCode ?? '—'}</Table.Td>
              <Table.Td>
                {(() => {
                  // ⚠ Правиться лише посилання/ієрархія наявного НЕключового поля: композиція й
                  // асоціація незмінні, ключ — частина бізнес-ключа. Сервер відмовить і інакше.
                  const field = definition.fields.find((f) => f.code === relation.fieldCode);
                  if (
                    !canEdit || onChangeLink === undefined || field === undefined
                    || relation.kind === 'Composition' || relation.kind === 'Association'
                    || field.isScopeField
                  ) {
                    return relation.targetRegistryCode ?? relation.linkKind ?? '—';
                  }
                  const current = field.id in linkEdits ? linkEdits[field.id] : relation.targetRegistryDefId;
                  // ⛔ AN-94 (L5-08): сервер НЕ віддає ні Id, ні код ЗАБОРОНЕНОГО довідника-цілі — обидва `null`, хоча
                  // зв'язок є (рядок `relations` буває лише для поля з ціллю). Це не «ціль не задано» (давні поля без
                  // цілі — окремі рядки `unlinked` нижче): міняти нічого, а підпис «оберіть довідник» збрехав би.
                  if (
                    !(field.id in linkEdits)
                    && relation.targetRegistryDefId === null
                    && relation.targetRegistryCode === null
                  ) {
                    return (
                      <Text size="sm" c="dimmed" data-relation-target-hidden={field.code}>
                        {t('registries.relationTargetHidden')}
                      </Text>
                    );
                  }
                  // ⚠ Перелік довідників ще їде або не прочитався: без опції поточної цілі `Select`
                  // показав би «—», тобто «зв'язку немає», хоча він є.
                  const known = current == null || registryOptions.some((o) => o.value === String(current));
                  const options = known
                    ? registryOptions
                    : [
                        ...registryOptions,
                        {
                          value: String(current),
                          label: current === relation.targetRegistryDefId && relation.targetRegistryCode != null
                            ? relation.targetRegistryCode
                            : `#${String(current)}`,
                        },
                      ];
                  // ⚠ Поле Lookup без цілі (давні дані до ent6 R1): без підпису вибір лишався
                  // порожнім і без пояснення. Підпис — вимкнена опція, обрати її знову не можна.
                  const missing = current === null || current === undefined;
                  return (
                    <Select
                      allowDeselect={false}
                      size="xs"
                      aria-label={t('registries.relationTargetFor', { field: field.code })}
                      error={missing}
                      value={missing ? '' : String(current)}
                      // ⛔ ent6 R1: «—» (зняти ціль) тут немає: поле Lookup без цілі приймало запис
                      // БУДЬ-ЯКОГО довідника, і сервер такий стан не приймає (`lookupTargetUnknown`).
                      // `options` = перелік + поточна ціль, якщо перелік її ще не містить.
                      data={
                        missing
                          ? [{ value: '', label: t('registries.relationTargetMissing'), disabled: true }, ...options]
                          : options
                      }
                      onChange={(next) => {
                        if (next !== null && next !== '') {
                          onChangeLink(field.id, Number(next));
                        }
                      }}
                    />
                  );
                })()}
              </Table.Td>
              <Table.Td>{relation.linkCount ?? '—'}</Table.Td>
            </Table.Tr>
          ))}
          {unlinked.map((field) => {
            const current = field.id in linkEdits ? linkEdits[field.id] : null;
            return (
              <Table.Tr key={`unlinked:${field.code}`} data-unlinked-lookup={field.code}>
                <Table.Td>
                  <Badge variant="light" color="gray">Lookup</Badge>
                </Table.Td>
                <Table.Td>{field.code}</Table.Td>
                <Table.Td>
                  {!canEdit || onChangeLink === undefined ? (
                    '—'
                  ) : (
                    <Select
                      allowDeselect={false}
                      size="xs"
                      aria-label={t('registries.relationTargetFor', { field: field.code })}
                      value={current === null || current === undefined ? '' : String(current)}
                      data={[{ value: '', label: '—' }, ...registryOptions]}
                      onChange={(next) => {
                        if (next !== null) onChangeLink(field.id, next === '' ? null : Number(next));
                      }}
                    />
                  )}
                </Table.Td>
                <Table.Td>—</Table.Td>
              </Table.Tr>
            );
          })}
        </Table.Tbody>
      </Table>
    </Stack>
  );
}

/**
 * Редактор правил довідника — **чотири види** (`H-10`).
 *
 * ⛔ Вид правила обирається лише при створенні: параметри і предикат означають
 * для кожного виду різне, і зміна виду при збережених параметрах дала б
 * правило, синтаксично ціле і таке, що перевіряє не те. Сервер це відхиляє;
 * форма не показує вибору там, де його немає.
 *
 * ⚠ Вимкнене правило лишається у списку. Правило, що колись діяло, — єдине
 * пояснення того, чому наявні записи виглядають саме так, і сховати його
 * означало б лишити адміністратора без відповіді.
 */
export function RegistryRules({
  rules,
  canEdit,
  onChange,
  onAdd,
}: {
  readonly rules: readonly RuleDraft[];
  readonly canEdit: boolean;
  readonly onChange: (index: number, rule: RuleDraft) => void;
  readonly onAdd: () => void;
}): JSX.Element {
  const focus = useListFocus(rules.length);

  return (
    <Stack gap="xs" ref={focus.container}>
      <Group justify="space-between" align="center">
        <Title order={2} size="h5">
          {t('registries.tabRules')}
        </Title>
        {canEdit && (
          <Button
            ref={focus.addButton}
            variant="default"
            onClick={() => {
              focus.added();
              onAdd();
            }}
          >
            {t('registries.addRule')}
          </Button>
        )}
      </Group>

      {/* ⛔ Підпис називає число «чотири» прямо: перелік, у якому хтось
          побачить п'ятий вид, і є той дефект, від якого стереже `H-10`. */}
      <Text size="xs" c="dimmed">
        {t('registries.rulesHint')}
      </Text>
      <Text size="xs" c="dimmed">
        {t('registries.tabHint.rulesExample')}
      </Text>

      {rules.length === 0 && <Text c="dimmed">{t('registries.noRules')}</Text>}

      {rules.map((rule, index) => (
        <Group key={rule.id ?? `new-${index}`} gap="xs" align="end" wrap="nowrap" data-focus-row="">
          <TextInput
            size="xs"
            miw={160}
            label={t('registries.ruleCode')}
            value={rule.code}
            disabled={!canEdit || rule.id !== null}
            onChange={(event) => onChange(index, { ...rule, code: event.currentTarget.value })}
          />

          {rule.id === null ? (
            <Select
              allowDeselect={false}
              size="xs"
              miw={150}
              label={t('registries.ruleKind')}
              value={rule.ruleKind}
              data={[...RuleKinds]}
              onChange={(next) => {
                if (next !== null) onChange(index, { ...rule, ruleKind: next });
              }}
            />
          ) : (
            <Badge variant="light" mb="xs">
              {rule.ruleKind}
            </Badge>
          )}

          <TextInput
            size="xs"
            flex={1}
            label={t('registries.expression')}
            value={rule.expression}
            disabled={!canEdit}
            error={canEdit && !isComplete(rule) ? t('registries.ruleIncomplete') : undefined}
            onChange={(event) =>
              onChange(index, { ...rule, expression: event.currentTarget.value })
            }
          />

          <Select
            allowDeselect={false}
            size="xs"
            miw={120}
            label={t('registries.severity')}
            value={rule.severity}
            data={[...Severities]}
            disabled={!canEdit}
            onChange={(next) => { if (next !== null) onChange(index, { ...rule, severity: next }); }}
          />

          <Checkbox
            mb="xs"
            label={t('registries.ruleActive')}
            checked={rule.isActive}
            disabled={!canEdit}
            onChange={(event) =>
              onChange(index, { ...rule, isActive: event.currentTarget.checked })
            }
          />
        </Group>
      ))}
    </Stack>
  );
}

/**
 * Мапінг: звідки береться значення поля (`ФВ-8.11`).
 *
 * ⛔ Тільки читання. Мапінг заводять на екрані джерела, де поруч є перелік
 * тегів; тут він потрібен, щоб відповісти на питання «звідки береться це
 * поле» — без нього поле, яке наповнює зовнішня система, виглядає як звичайне,
 * а правити його марно.
 *
 * ⚠ Показані ОБИДВІ одиниці: розбіжність між одиницею джерела і цільовою —
 * «найчастіше джерело мовчазних розбіжностей у числах» (`ФВ-16.9`).
 */
export function RegistryMappings({
  definition,
}: {
  readonly definition: RegistryDefinitionDto;
}): JSX.Element {
  if (definition.mappings.length === 0) {
    return (
      <Stack gap="xs">
        <Title order={2} size="h5">
          {t('registries.tabMapping')}
        </Title>
        <Text c="dimmed">{t('registries.noMappings')}</Text>
      </Stack>
    );
  }

  return (
    <Stack gap="xs">
      <Title order={2} size="h5">
        {t('registries.tabMapping')}
      </Title>

      <Table striped highlightOnHover className="ecr-registry-table">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('registries.field')}</Table.Th>
            <Table.Th>{t('registries.source')}</Table.Th>
            <Table.Th>{t('registries.sourceField')}</Table.Th>
            <Table.Th>{t('registries.transform')}</Table.Th>
            <Table.Th>{t('registries.units')}</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {definition.mappings.map((mapping) => (
            <Table.Tr key={mapping.fieldMapId}>
              <Table.Td>{mapping.fieldCode}</Table.Td>
              <Table.Td>{mapping.sourceCode}</Table.Td>
              <Table.Td>{mapping.sourceField}</Table.Td>
              <Table.Td>{mapping.transformCode ?? '—'}</Table.Td>
              <Table.Td>
                {(mapping.sourceUnitCode ?? '—') + ' → ' + (mapping.targetUnitCode ?? '—')}
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Stack>
  );
}

/**
 * Історія опису довідника (`ФВ-8.12`).
 *
 * ⛔ Показується ПРИЧИНА, а не діагностичний diff. Питання, на яке цей екран
 * відповідає, — «чому тут з'явилося це поле», і відповідь на нього пише автор
 * зміни, а не система. Знімки `oldJson`/`newJson` лишаються в журналі для
 * розслідування, але на екрані вони витіснили б єдине, що читається.
 *
 * ⚠ Автор показується ІМ'ЯМ, а не голим `changedByUserId` (сиблінг-виправлення
 * до того, що вже пропущено в `AuditPage.tsx`): число саме по собі не
 * відповідає на «хто це зробив» нікому, крім того, хто тримає в голові
 * таблицю користувачів. Мапу `userId → displayName` будує сторінка
 * (`RegistryConstructorPage.tsx`, окремий запит `/api/v1/users`) — цей
 * компонент лишається чистим і не знає, звідки мапа взялася.
 *
 * ⛔ Порожня мапа НЕ падає і не ховає рядок: право читати перелік
 * користувачів (`Security.ManageUsers`) — ІНШЕ право за `Registry.View`, і
 * глядач без нього однаково має побачити ЦЕЙ запис історії — просто без
 * імені автора, з голим ідентифікатором і бейджем «нерозв'язано». Те саме —
 * коли користувача видалили і його немає в першій сторінці переліку.
 */
export function RegistryHistory({
  entries,
  userNames,
  usersResolved,
}: {
  readonly entries: readonly RegistryHistoryEntryDto[];

  /** Мапа `userId → displayName` — будує сторінка з відповіді `/api/v1/users`. */
  readonly userNames: ReadonlyMap<number, string>;

  /**
   * Чи запит переліку користувачів уже ЗАВЕРШИВСЯ (успіхом або відмовою, у
   * т.ч. `403`).
   *
   * ⚠ Доки він ще триває, бейдж «нерозв'язано» НЕ показуємо: мапа порожня і
   * під час завантаження теж, і без цього прапорця бейдж спалахнув би на мить
   * навіть у того, хто МАЄ право, — і одразу зник, щойно відповідь прийде.
   */
  readonly usersResolved: boolean;
}): JSX.Element {
  if (entries.length === 0) {
    return (
      <Stack gap="xs">
        <Title order={2} size="h5">
          {t('registries.tabHistory')}
        </Title>
        <Text c="dimmed">{t('registries.noHistory')}</Text>
      </Stack>
    );
  }

  return (
    <Stack gap="xs">
      <Title order={2} size="h5">
        {t('registries.tabHistory')}
      </Title>

      <Table striped highlightOnHover className="ecr-registry-table">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('registries.changedAt')}</Table.Th>
            <Table.Th>{t('registries.operation')}</Table.Th>
            <Table.Th>{t('registries.reason')}</Table.Th>
            <Table.Th>{t('registries.author')}</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {entries.map((entry) => (
            <Table.Tr key={`${entry.changedAt}:${entry.operation}`}>
              {/* ⚠ БЕЗ `dateOnly`: `changedAt` — МОМЕНТ зміни в UTC
                  (`RegistryHistoryEntryDto`, `Format: date-time`), і година
                  тут не декорація. Питання, на яке дивляться в цій колонці, —
                  «яка з двох правок опису була пізніша»; календарний день на
                  нього не відповідає, бо правки опису довідника лягають
                  пачками в один день.

                  ⚠ `precise` теж НЕ поставлено: секунда тут нічого не
                  вирішує — ключ рядка й так `changedAt:operation`, а дві
                  правки в одну хвилину відрізняються операцією і причиною, а
                  не секундою. Зайва точність на екрані читається як
                  важливість (див. `TimestampProps.precise`). Точне значення
                  нікуди не діло́ся — воно в `dateTime`. */}
              <Table.Td>
                <Timestamp value={entry.changedAt} />
              </Table.Td>
              <Table.Td>{entry.operation}</Table.Td>
              <Table.Td>{entry.changeReason ?? '—'}</Table.Td>
              <Table.Td>
                <HistoryAuthor
                  userId={entry.changedByUserId}
                  userNames={userNames}
                  usersResolved={usersResolved}
                />
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Stack>
  );
}

/**
 * Одна клітинка автора запису історії — ім'я, або голий ідентифікатор і
 * бейдж, коли ім'я нерозв'язне (`RegistryHistory` вище).
 */
function HistoryAuthor({
  userId,
  userNames,
  usersResolved,
}: {
  readonly userId: number;
  readonly userNames: ReadonlyMap<number, string>;
  readonly usersResolved: boolean;
}): JSX.Element {
  const name = userNames.get(userId);
  if (name !== undefined) return <>{name}</>;

  // Запит переліку користувачів ще триває: показати голий ідентифікатор БЕЗ
  // бейджа — інакше «нерозв'язано» спалахнуло б на мить у кожного, у кого
  // право є.
  if (!usersResolved) return <>{userId}</>;

  return (
    <Group gap="xs" wrap="nowrap">
      <Text span>{userId}</Text>
      <Badge size="xs" variant="light" color="gray">
        {t('registries.userUnresolved')}
      </Badge>
    </Group>
  );
}



