import { useRef, useState, type JSX } from 'react';
import { Alert, Badge, Button, Group, Modal, Select, Stack, Table, Text } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import {
  FallbackExportFileName,
  fetchUiStringExport,
  importUiStrings,
  isApplicable,
  rowErrorText,
  translationLanguages,
  type UiStringImportReport,
} from '@/features/localization/api';
import { useLanguages } from '@/shared/i18n/useLanguages';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showApiError, showDone } from '@/shared/ui/notify';
import { can, useSession } from '@/shared/session/useSession';
import { t } from '@/shared/i18n';
import { usePendingLoading } from '@/features/common/usePendingLoading';

/**
 * Обмін перекладом інтерфейсу через CSV (`BE-13` ч.2).
 *
 * ⛔ Перегляд перед записом — не крок майстра, який можна пропустити, а сам
 * механізм захисту, і причина та сама, що в імпорті аркуша
 * (`features/import/ImportPanel.tsx`): файл, застосований наосліп, непомітно
 * перезаписує чужу роботу. Тому перший виклик ЗАВЖДИ `dryRun=true`, а
 * `dryRun=false` надсилає лише кнопка, яка з'являється після звіту.
 *
 * ⛔ Помилки стрічок показані ТЕКСТОМ каталогу, а не `messageKey`. Сирий
 * `err.ECR-REQ-0422.uiStringDuplicateKey` у таблиці — це та сама `D-138`, що
 * колись показала `login.title` замість назви системи: виглядає технічно і
 * тому «так і задумано», а насправді людина не знає, що робити з файлом.
 *
 * ⛔ Без права `System.ManageLocalization` панелі немає зовсім. Сам маршрут
 * `/admin/ui-strings` уже під цим правом (`app/routes.ts`), і перевірка тут
 * виглядає зайвою — але вона не про маршрут, а про те, що сервер відповість
 * `403` обом діям. Обіцянка компонента має триматися там, де його змонтують,
 * а не там, де його змонтували вперше.
 */

/*
 * ⛔ П'ять нових написів цього екрана йдуть через `t()`, хоч рядків під них у
 * `09-seed.sql` ЩЕ НЕМАЄ: сід заводить інтегратор окремим комітом одразу за
 * цим. Отже до того коміта червоніють два сторожі, і це очікуваний стан
 * процесу, а не дефект:
 *   • `EndpointCoverageTests.Кожен_рядок_якого_просить_клієнт_є_в_каталозі`
 *     назве рівно ці п'ять ключів;
 *   • `a11y` («Технічні ключі на екрані») побачить `⟦uiStrings.exportCsv⟧`
 *     і решту.
 *
 * ⛔ Англійський літерал тут був би ГІРШИМ за червоний гейт, і саме тому його
 * тут немає. Літерал нічого не червонить — він мовчки виводить екран
 * перекладу з-під обох сторожів і лишає напис, який НЕМОЖЛИВО перекласти:
 * рівно той борг, що вже лежить у `shared/ui/notify.ts` і
 * `shared/ui/PageHeader.tsx` і якого ніхто не прибрав. Наявність тих місць —
 * борг, а не дозвіл.
 *
 * Ключі, які має завести сід: `uiStrings.exportCsv`, `uiStrings.importCsv`,
 * `uiStrings.importCounts` (`{added}`, `{updated}`, `{unchanged}`),
 * `uiStrings.importBlockedHint`, `uiStrings.importReady`.
 */

export function UiStringsCsvPanel({
  preferredLanguage,
}: {
  /** ✎ C-01: мова колонки «Translation» сторінки — стартове значення селектора CSV (коли вона придатна для перекладу). */
  readonly preferredLanguage?: string | undefined;
} = {}): JSX.Element | null {
  const session = useSession();
  const languages = useLanguages();
  const queryClient = useQueryClient();
  const picker = useRef<HTMLInputElement>(null);

  const targets = translationLanguages(languages.data);

  /*
   * ⚠ Обрана мова — ОДНА на обидві дії. Два окремих поля («мова експорту» і
   * «мова імпорту») дали б стан, у якому вивантажують казахську, а
   * завантажують російську, і помітити це можна лише після запису.
   */
  const [chosen, setChosen] = useState<string | null>(null);
  const preferred = targets.find((language) => language.code === preferredLanguage)?.code;
  const lang = chosen ?? preferred ?? targets[0]?.code ?? null;

  /*
   * ⛔ Зберігається сам `File`, а не його вміст і не «ознака, що файл був»:
   * «Застосувати» має надіслати ТОЙ САМИЙ файл, який щойно показали у звіті.
   * Перечитування з поля дало б інший файл, якби його встигли підмінити.
   */
  const [file, setFile] = useState<File | null>(null);
  const [report, setReport] = useState<UiStringImportReport | null>(null);
  const [exporting, setExporting] = useState(false);
  const [exportError, setExportError] = useState<unknown>(null);

  const preview = useMutation({
    mutationFn: (input: { lang: string; file: File }) =>
      importUiStrings({ lang: input.lang, file: input.file, dryRun: true }),
    onSuccess: setReport,
    onError: showApiError,
  });

  // ⚠ `ФВ-14.26`: спінер на кнопці — лише після 100 мс дії, не з першого кадру.
  const previewLoading = usePendingLoading(preview.isPending);

  const apply = useMutation({
    mutationFn: (input: { lang: string; file: File }) =>
      importUiStrings({ lang: input.lang, file: input.file, dryRun: false }),
    onSuccess: async (result) => {
      // Каталог редактора перечитується цілком: імпорт зачіпає ключі, яких
      // немає на екрані, і часткове оновлення показало б половину змін.
      await queryClient.invalidateQueries({ queryKey: ['ui-strings'] });

      setReport(null);
      setFile(null);
      showDone(t('uiStrings.saved', { revision: result.revision }));
    },
    onError: showApiError,
  });

  const applyLoading = usePendingLoading(apply.isPending);

  // ⛔ Після всіх хуків, а не перед ними: ранній вихід над `useState` міняв би
  // кількість хуків між рендерами, щойно відповідь `/me` доїде.
  if (!can(session.data, 'System.ManageLocalization')) return null;

  // ⚠ Мов, придатних для перекладу, може не бути взагалі (реєстр із самим
  // еталоном або відмова `GET /languages`). Елемент без даних не малюється
  // (`D15-06`): обидві дії однаково вимагають мови-цілі.
  if (lang === null) return null;

  const runExport = async (): Promise<void> => {
    if (exporting) return;
    setExporting(true);
    setExportError(null);

    try {
      const downloaded = await fetchUiStringExport(lang);
      saveBlob(downloaded.blob, downloaded.fileName ?? FallbackExportFileName);
    } catch (failure) {
      setExportError(failure);
    } finally {
      setExporting(false);
    }
  };

  const close = (): void => {
    setReport(null);
    setFile(null);
  };

  return (
    <>
      <Stack gap="xs" mb="md">
        <Group gap="xs" align="end" justify="flex-end">
          <Select
            size="xs"
            miw={160}
            label={t('uiStrings.csvLanguage')}
            data={targets.map((language) => ({
              value: language.code,
              label: language.nameNative,
            }))}
            value={lang}
            onChange={(value) => setChosen(value)}
            allowDeselect={false}
            data-testid="ui-strings-csv-language"
          />

          <Button variant="default" loading={exporting} onClick={() => void runExport()}>
            {t('uiStrings.exportCsv')}
          </Button>

          {/* ⚠ Прихований `input[type=file]` за кнопкою: рідний елемент не
              піддається оформленню, але саме він дає діалог вибору файлу і
              працює з клавіатури (той самий прийом, що в `ImportPanel`). */}
          <input
            ref={picker}
            type="file"
            accept=".csv,text/csv"
            hidden
            aria-hidden="true"
            tabIndex={-1}
            data-testid="ui-strings-csv-file"
            onChange={(event) => {
              const picked = event.currentTarget.files?.[0];

              if (picked !== undefined) {
                setFile(picked);

                // ⛔ ЗАВЖДИ перевірка, ніколи запис: `dryRun` тут літерал у
                // виклику, а не прапорець зі стану. Стан, який можна виставити
                // не туди, і є той спосіб, яким «застосувати без перегляду»
                // повертається в код непомітно.
                preview.mutate({ lang, file: picked });
              }

              // Скидання дозволяє обрати ТОЙ САМИЙ файл удруге: без нього
              // повторний вибір не викликає `change`, і кнопка «не працює».
              event.currentTarget.value = '';
            }}
          />

          <Button
            variant="default"
            loading={previewLoading}
            onClick={() => picker.current?.click()}
          >
            {t('uiStrings.importCsv')}
          </Button>
        </Group>

        {exportError !== null && <ErrorAlert error={exportError} />}
      </Stack>

      <Modal opened={report !== null} onClose={close} title={t('import.title')} size="xl">
        {report !== null && (
          <Stack gap="sm" data-testid="ui-strings-import-report">
            <Group gap="xs">
              <Badge variant="light">
                {t('uiStrings.importCounts', {
                  added: report.added,
                  updated: report.updated,
                  unchanged: report.unchanged,
                })}
              </Badge>
              {report.errors.length > 0 && (
                <Badge color="statusError">
                  {t('import.rejected', { count: report.errors.length })}
                </Badge>
              )}
            </Group>

            {report.errors.length > 0 ? (
              <>
                {/* ⛔ Причина названа ДО таблиці: людина має спершу дізнатися,
                    що не записано нічого, і лише потім читати перелік.
                    Зворотний порядок читається як «частину прийнято, ось
                    відхилені». */}
                <Alert color="statusWarning" title={t('import.blockedTitle')}>
                  {t('uiStrings.importBlockedHint')}
                </Alert>

                <Table striped withTableBorder className="ecr-sticky-head">
                  <Table.Thead>
                    <Table.Tr>
                      <Table.Th>{t('import.row')}</Table.Th>
                      <Table.Th>{t('uiStrings.key')}</Table.Th>
                      <Table.Th>{t('import.reason')}</Table.Th>
                    </Table.Tr>
                  </Table.Thead>
                  <Table.Tbody>
                    {report.errors.map((failure) => (
                      <Table.Tr key={`${String(failure.row)}:${failure.key}`}>
                        <Table.Td>{failure.row}</Table.Td>

                        {/* ⚠ `data-allow-dotted`: ключ каталогу тут — ДАНІ
                            звіту, а не неперекладений напис (`D-138`). */}
                        <Table.Td data-allow-dotted>
                          <Text size="xs">{failure.key}</Text>
                        </Table.Td>
                        <Table.Td>{rowErrorText(failure.messageKey, failure.key, failure.params)}</Table.Td>
                      </Table.Tr>
                    ))}
                  </Table.Tbody>
                </Table>
              </>
            ) : (
              <Text size="sm">{t('uiStrings.importReady')}</Text>
            )}

            <Group justify="flex-end">
              <Button variant="default" onClick={close}>
                {t('common.cancel')}
              </Button>
              <Button
                disabled={!isApplicable(report) || file === null}
                loading={applyLoading}
                onClick={() => {
                  // ⛔ B149: спінер (`usePendingLoading`) вмикається лише через 100 мс, і поки запис летить чи
                  // каталог перечитується, кнопка активна — другий клік слав другий запис того самого файлу.
                  if (file === null || apply.isPending) return;
                  apply.mutate({ lang, file });
                }}
              >
                {t('import.apply')}
              </Button>
            </Group>
          </Stack>
        )}
      </Modal>
    </>
  );
}

/**
 * Віддає blob браузеру як завантаження.
 *
 * ⚠ URL звільняється одразу після кліку: інакше кожен експорт тримав би весь
 * файл у пам'яті вкладки до її закриття.
 */
function saveBlob(blob: Blob, fileName: string): void {
  const url = URL.createObjectURL(blob);

  try {
    const anchor = document.createElement('a');
    anchor.href = url;
    anchor.download = fileName;
    anchor.style.display = 'none';
    document.body.appendChild(anchor);
    anchor.click();
    anchor.remove();
  } finally {
    URL.revokeObjectURL(url);
  }
}
