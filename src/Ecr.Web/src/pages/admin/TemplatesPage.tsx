import { useMemo, useState, type JSX } from 'react';
import { Anchor, Button, Group, Text, TextInput } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { templatesListQuery } from '@/features/templates/templateQueries';
import type {
  CreateTemplateRequest,
  TemplateIdResponse,
  TemplateVersionsForTemplate,
  TemplateVersionSummary,
} from '@/api/types';
import {
  documentCount,
  draftCount,
  filterTemplateRows,
  publishedCount,
  toTemplateListRow,
  type TemplateListRow,
} from '@/features/templates/templateListModel';
import { can, useSession } from '@/shared/session/useSession';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { fieldProblem } from '@/shared/ui/fieldProblem';
import { FilterBar } from '@/shared/ui/FilterBar';
import { DialogFooter, FormModal } from '@/shared/ui/FormModal';
import { ListPage } from '@/shared/ui/ListPage';
import { LocalizedInput, hasAnyText, type LocalizedValue } from '@/shared/ui/LocalizedInput';
import type { StatItem, StatStripItems } from '@/shared/ui/StatStrip';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { TruncatedListNote } from '@/shared/ui/TruncatedListNote';
import { TwoLine } from '@/shared/ui/TwoLine';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import { showApiError, showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';
import { versionLabel } from '@/features/templates/versionLabel';
import { useTemplateImport } from '@/features/templates/TemplateImportLauncher';

/**
 * Перелік шаблонів (`UI-34`): поточна версія, чернетка, стан.
 *
 * Макет: `docs/design/hybrid/screens-templates.js` → «1. /admin/templates —
 * перелік» (`ListPage + StatStrip`, `KIT.md` §1.5 і §3): шапка з поясненням і
 * однією головною дією, смуга показників, один рядок фільтрів, таблиця; клац
 * по рядку веде на картку шаблону.
 *
 * ⚠ Ланцюжок бейджів УСІХ версій і кнопка «New version» у рядку прибрані за
 * макетом: історія версій і клон живуть на картці шаблону
 * (`TemplateVersionsSection`, `NewTemplateVersionModal`), а перелік відповідає
 * на «що зараз чинне і що в роботі». Ревізія вигляду (`PresentationRevision`,
 * D-16) лишається біля поточної версії — без неї незрозуміло, чому кеш
 * оновився без нової версії.
 */
export function TemplatesPage(): JSX.Element {
  const queryClient = useQueryClient();
  const session = useSession();

  const [creating, setCreating] = useState(false);
  const [code, setCode] = useState('');
  const [name, setName] = useState<LocalizedValue>({});
  const [codeError, setCodeError] = useState<string | null>(null);

  // ⛔ PSS-19c: усі шаблони, а не перші 100 мовчки (`templatesListQuery` — спільний опис ключа й читання).
  const templates = useQuery(templatesListQuery);

  const items = templates.data?.items ?? [];
  const templateIds = items.map((template) => template.id);

  /*
   * ⛔ BR-07: до цього тут стояв `useQueries` — ОКРЕМИЙ HTTP-запит версій на
   * КОЖЕН шаблон переліку (N шаблонів → N запитів; підтверджений 2026-09-25
   * пробіл продуктивності). Версії читалися ПО ШАБЛОНУ:
   * `GET /api/v1/templates/{id}/versions` (до аудиту сторінка била в
   * `/api/v1/template-versions`, якого не існує, — `A7-03`).
   *
   * Тепер — ОДИН запит на весь видимий перелік:
   * `GET /api/v1/templates/versions?ids=...` (`TemplatesController.
   * ListVersionsForTemplates` → `ListTemplateVersionsHandler.HandleBatchAsync`).
   *
   * ⚠ Ключ кешу — `queryKeys.templates.versionsBatch(ids)`: навмисно НЕ
   * префікс і не суфікс `versionsOf(id)`/`allVersionsOf()` — ті лишаються
   * ОКРЕМИМ записом, бо на них і далі спираються ІНШІ екрани
   * (`TemplateVersionsSection`, `ExpressionsPage`, `TemplateVersionPage`,
   * `CreateProjectModal`, `breadcrumbResolvers`).
   */
  const versionsBatch = useQuery({
    queryKey: queryKeys.templates.versionsBatch(templateIds),
    queryFn: () => {
      const idsQuery = templateIds.map((id) => `ids=${id}`).join('&');
      return apiFetch<readonly TemplateVersionsForTemplate[]>(
        `/api/v1/templates/versions?${idsQuery}`,
      );
    },
    enabled: templateIds.length > 0,
  });

  const versionsError = versionsBatch.error;

  /**
   * Створення шаблону (`ФВ-2.1`).
   *
   * ⛔ Дії не було в інтерфейсі зовсім: сторож вважав `POST /templates`
   * досяжним лише тому, що клієнт читає `GET /templates` тією ж адресою
   * (`A7-42`). Тобто перший шаблон системи неможливо було завести інакше, як
   * запитом повз інтерфейс.
   */
  const create = useMutation({
    mutationFn: () =>
      apiFetch<TemplateIdResponse>('/api/v1/templates', {
        method: 'POST',
        body: JSON.stringify({ code: code.trim(), nameL10n: name } satisfies CreateTemplateRequest),
      }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.list() });
      setCreating(false);
      setCode('');
      setName({});
      showDone(t('templates.created'));
    },
    // ✎ AC-2 (тестер 06.12, «тост перекриває підпис»): відмова про введене (код зайнятий, недопустимий) — під полем коду.
    onError: (error) => {
      const problem = fieldProblem(error);
      if (problem === null) showApiError(error);
      else setCodeError(problem.message);
    },
  });

  const editable = can(session.data, 'Template.Edit');
  // Імпорт пакета шаблону (`Template.Import`): другорядна дія шапки; діалог — ледачий чанк.
  const templateImport = useTemplateImport();

  const navigate = useNavigate();
  const [params] = useSearchParams();
  const [stat, setStat] = useUrlState('stat');
  const setParams = useUrlParamsSetter();

  /*
   * Версії РЯДКА — за ідентифікатором шаблону, а не за позицією рядка.
   *
   * ⛔ Доти тут стояло `versionQueries[index]`, де `index` — позиція в
   * `page.items.map(...)`. Поки порядок рядків збігався з порядком відповіді
   * сервера, формула працювала; шапка `DataTable` цей порядок ПЕРЕСТАВЛЯЄ, і та
   * сама формула віддала б рядку ЧУЖИЙ перелік версій — посилання вело б на
   * версію іншого шаблону, лишаючись при цьому цілком правдоподібним на вигляд.
   *
   * ⚠ Тепер джерело — Map за `templateId` із ОДНІЄЇ пакетної відповіді, а не
   * позиція в масиві паралельних запитів: те саме правило, новий носій.
   */
  /*
   * ⚠ Рядки будуються лише коли прийшли І шаблони, І версії: рядок без версій
   * показав би «Not published yet» там, де версії просто ще вантажаться.
   * `undefined` — це «ще не знаємо» для `DataTable` (скелет), не «порожньо».
   */
  const rows = useMemo<readonly TemplateListRow[] | undefined>(() => {
    if (templates.data === undefined) return undefined;
    if (templates.data.items.length > 0 && versionsBatch.data === undefined) return undefined;

    const versionsOf = new Map<number, readonly TemplateVersionSummary[]>(
      (versionsBatch.data ?? []).map((entry) => [entry.templateId, entry.versions]),
    );

    return templates.data.items.map((template) =>
      toTemplateListRow(template, versionsOf.get(template.id) ?? []),
    );
  }, [templates.data, versionsBatch.data]);

  const query = params.get('q');
  const state = params.get('state');
  const filtered = query !== null || state !== null || stat !== null;

  const visible = useMemo(
    () => (rows === undefined ? undefined : filterTemplateRows(rows, { query, state, stat })),
    [rows, query, state, stat],
  );

  const versionLink = (templateId: number, version: TemplateVersionSummary): JSX.Element => (
    <Anchor
      component={Link}
      size="sm"
      ff="monospace"
      to={`/admin/templates/${String(templateId)}/versions/${String(version.id)}`}
      // ⛔ Посилання на версію живе в рядку, що сам веде на картку шаблону:
      // без цього клац по версії відкрив би версію і тут-таки картку.
      onClick={(event) => event.stopPropagation()}
    >
      {versionLabel(version)}
    </Anchor>
  );

  /*
   * ⚠ Шість колонок макета: Template · Current version · Draft · Documents ·
   * Updated · State. Чого сервер не віддає (момент правки чернетки), того в
   * клітинках немає (`D15-06`): під чернеткою — хто і коли її СТВОРИВ.
   */
  /*
   * ⚠ Поля нового контракту (`TemplateListSummary`) необов'язкові: до нього
   * сервер їх не віддає, і тоді колонки «Documents»/«Updated» і показник
   * «documents using them» не малюються взагалі (`D15-06`), а не стоять нулями.
   */
  const hasDocuments = rows?.some((row) => row.template.documentCount !== undefined) ?? false;
  const hasUpdated = rows?.some((row) => row.template.updatedAt !== undefined) ?? false;

  const allColumns: readonly (DataTableColumn<TemplateListRow> | null)[] = [
    {
      key: 'code',
      label: t('templates.card'),
      minWidth: 200,

      /*
       * ⛔ `UI-09`: код — ПОСИЛАННЯ на картку шаблону; без нього з переліку не
       * було входу на сам шаблон. Два рядки, як у макеті: назва-посилання і
       * код під нею; без назви посиланням стає сам код.
       *
       * ⚠ `sortValue` явно: `render` дає вузол, сортувати треба за тим, що
       * людина бачить першим рядком.
       */
      render: (row) => {
        const link = (
          <Anchor
            component={Link}
            size="sm"
            to={`/admin/templates/${String(row.template.id)}`}
            onClick={(event) => event.stopPropagation()}
          >
            {row.name.length > 0 ? row.name : row.template.code}
          </Anchor>
        );

        return row.name.length > 0 ? (
          <TwoLine primary={link} secondary={row.template.code} mono />
        ) : (
          link
        );
      },
      sortValue: (row) => (row.name.length > 0 ? row.name : row.template.code),
    },
    {
      key: 'current',
      label: t('templates.currentVersion'),
      sortValue: (row) => row.current?.version ?? '',
      render: (row) => {
        if (row.current !== null) {
          return (
            <Group gap="xs" wrap="nowrap">
              {versionLink(row.template.id, row.current)}
              {/* ✎ AC-14: «Appearance revision N» — технічний лічильник; у переліку його немає (лишається в деталях версії). */}
            </Group>
          );
        }

        if (row.lastDeprecated !== null) {
          return (
            <TwoLine
              primary={versionLink(row.template.id, row.lastDeprecated)}
              secondary={t('templates.noCurrentVersion')}
            />
          );
        }

        return (
          <Text size="sm" c="dimmed">
            {t('templates.notPublished')}
          </Text>
        );
      },
    },
    {
      key: 'draft',
      label: t('templates.draft'),
      sortValue: (row) => row.draft?.version ?? '',
      render: (row) => {
        if (row.draft === null) return null;

        const author = row.template.draftAuthorDisplayName ?? null;

        return author === null ? (
          versionLink(row.template.id, row.draft)
        ) : (
          <TwoLine
            primary={versionLink(row.template.id, row.draft)}
            secondary={t('templates.draftBy', { name: author })}
          />
        );
      },
    },
    !hasDocuments ? null : {
      key: 'documents',
      label: t('templates.documents'),
      num: true,
      title: t('templates.documentsHint'),
      sortValue: (row) => row.template.documentCount ?? 0,
      render: (row) => row.template.documentCount ?? null,
    },
    !hasUpdated ? null : {
      key: 'updated',
      label: t('templates.updated'),
      sortValue: (row) => row.template.updatedAt ?? '',
      render: (row) => <Timestamp value={row.template.updatedAt} dateOnly />,
    },
    {
      key: 'state',
      label: t('templates.state'),
      sortValue: (row) => row.state ?? '',
      render: (row) =>
        row.state === null ? null : row.state === 'Archived' ? (
          // ⚠ Архів — стан ШАБЛОНУ, не версії: словник `project` має той самий
          // `Archived` (muted), а в `version` його немає.
          <StatusBadge kind="project" state="Archived" quiet />
        ) : (
          <StatusBadge kind="version" state={row.state} quiet />
        ),
    },
  ];
  const columns = allColumns.filter(
    (column): column is DataTableColumn<TemplateListRow> => column !== null,
  );

  const documents = rows === undefined ? null : documentCount(rows);

  /*
   * ⚠ Смуга — лише з повних даних: показник «0 drafts», порахований до приходу
   * версій, був би неправдою, а не нулем (`StatStrip`: нуль — це дані).
   * «documents using them» — лише документи проєктів, видимих читачеві
   * (`TemplateSummary.documentCount`).
   */
  const stats =
    rows === undefined || rows.length === 0
      ? undefined
      : {
          label: t('templates.stats'),
          items: withDocuments(documents, [
            { id: 'all', label: t('templates.stat.all'), value: rows.length, filter: false },
            {
              id: 'published',
              label: t('templates.stat.published'),
              value: publishedCount(rows),
              hint: t('templates.stat.publishedHint'),
            },
            {
              id: 'drafts',
              label: t('templates.stat.drafts'),
              value: draftCount(rows),
              hint: t('templates.stat.draftsHint'),
            },
          ] as const),
          active: stat,
          onSelect: setStat,
        };

  return (
    <>
      <ListPage
        header={{
          title: t('templates.title'),
          count: rows?.length,
          // Пояснення сторінки ЗАМІСТЬ пояснення маршруту; `<p>` у `<p>` теж зник (batch-2-a, дефект 3).
          description: t('templates.subtitle'),
          primary: editable
            ? { label: t('templates.create'), onClick: () => setCreating(true) }
            : undefined,
          secondary: templateImport.allowed
            ? [{ label: t('templatePackage.importAction'), onClick: templateImport.open }]
            : undefined,
        }}
        stats={stats}
        filters={
          rows === undefined || rows.length === 0 ? null : (
            <FilterBar
              search={{
                label: t('templates.search'),
                placeholder: t('templates.searchPlaceholder'),
              }}
              filters={[
                {
                  id: 'state',
                  label: t('templates.state'),
                  placeholder: t('templates.stateAll'),
                  // ⚠ Ключі літералами: сторож `EndpointCoverageTests` має
                  // бачити, які рядки каталогу доходять до екрана.
                  options: [
                    { value: 'Published', label: t('status.version.Published') },
                    { value: 'Draft', label: t('status.version.Draft') },
                    { value: 'Deprecated', label: t('status.version.Deprecated') },
                    { value: 'Archived', label: t('status.project.Archived') },
                  ],
                },
              ]}
              clearLabel={t('filters.clear')}
            />
          )
        }
        table={
          /*
           * ⛔ Помилка версій підмішана до помилки переліку навмисно: інакше
           * шаблони показувалися б без поточних версій — тобто «не
           * опубліковано» замість «версії не завантажилися» (ФВ-14.22).
           *
           * ⚠ `rows` — `undefined`, доки дані не прийшли: `?? []` перетворило б
           * «ще не питали» на «порожньо» (`DataTable` тримає стани сам).
           */
          <>
          <DataTable<TemplateListRow>
            columns={columns}
            rows={visible}
            rowKey={(row) => String(row.template.id)}
            urlSortParam="sort"
            isPending={templates.isPending || (rows === undefined && versionsBatch.isPending)}
            error={templates.error ?? versionsError}
            emptyTitle={t('templates.empty')}
            emptyHint={t('templates.emptyHint')}
            filtered={filtered}
            noMatchTitle={t('templates.noMatch')}
            onClearFilters={() => setParams({ q: null, state: null, stat: null })}
            clearFiltersLabel={t('filters.clear')}
            onRowClick={(row) => navigate(`/admin/templates/${String(row.template.id)}`)}
            onRetry={() => {
              void templates.refetch();
              void versionsBatch.refetch();
            }}
          />
          {/* PSS-19c / L4: перелік дочитано лише до запобіжника — сказано прямо. */}
          <TruncatedListNote list={templates.data} />
          </>
        }
      />

      <FormModal opened={creating} onClose={() => setCreating(false)} title={t('templates.create')}>
        {/* ⚠ Код — це бізнес-ключ шаблону: за ним на нього посилаються
            проєкти, і змінити його потім не можна. */}
        <TextInput
          label={t('templates.code')}
          description={t('templates.codeHint')}
          value={code}
          error={codeError}
          onChange={(event) => {
            setCode(event.currentTarget.value);
            setCodeError(null);
          }}
          data-autofocus
        />

        <LocalizedInput
          label={t('templates.name')}
          description={t('templates.nameHint')}
          value={name}
          onChange={setName}
        />

        <DialogFooter mt="md">
          <Button variant="default" onClick={() => setCreating(false)}>
            {t('common.cancel')}
          </Button>
          <Button
            data-dialog-primary
            disabled={code.trim().length === 0 || !hasAnyText(name)}
            loading={create.isPending}
            onClick={() => {
              // ⛔ B149 (KIT §6.9): діалог змонтований завжди, «Cancel» форму не скидає — кнопка закритого `Modal`
              // (~200 мс у DOM) заводила шаблон уже після відмови.
              if (!creating || create.isPending) return;
              create.mutate();
            }}
          >
            {t('common.save')}
          </Button>
        </DialogFooter>
      </FormModal>

      {templateImport.dialog}
    </>
  );
}

/**
 * Четвертий показник смуги — лише коли сервер віддає лічильник документів.
 *
 * ⚠ Окрема функція, а не умовний елемент масиву: `StatStripItems` — союз
 * кортежів (`L4` у типі), і масив із `null` у нього не вкладається.
 */
function withDocuments(
  documents: number | null,
  base: readonly [StatItem, StatItem, StatItem],
): StatStripItems {
  if (documents === null) return base;

  return [
    ...base,
    {
      id: 'documents',
      label: t('templates.stat.documents'),
      value: documents,
      hint: t('templates.stat.documentsHint'),
    },
  ];
}
