import { t } from '@/shared/i18n';
import { humanRowKeyParams } from '@/features/grid/rowKeyText';

/**
 * Текст причини прогону збору (`itg.CollectionRun.ErrorMessage`) мовою
 * інтерфейсу (аудит U12).
 *
 * ⛔ Збирач пише причину КОНВЕРТОМ — ключ каталогу, параметри й вкладена
 * причина (`JobProgressMessageEnvelope`, `Q-326`: `{"k":…,"p":{…},"i":{…}}`),
 * — бо в момент запису мова читача невідома. Показати його сирим означало б
 * JSON на екрані; показати готове речення сервера — українську на англійському
 * інтерфейсі (саме так було до U12).
 *
 * ⚠ Рядок, що НЕ є конвертом (прогони до U12, відмова в автентифікації,
 * покинутий прогін), повертається як є: це вже текст, і іншого в базі немає.
 * Так само — конверт із ключем, якого цей файл не знає (новіший сервер): сирий
 * рядок чесніший за вгаданий переклад.
 *
 * ⚠ Ключі — ЛІТЕРАЛАМИ в `render`, а не `t(envelope.k)`: так сторож
 * `EndpointCoverageTests` бачить кожен і звіряє його з `09-seed.sql`.
 * `{message}` — зарезервоване ім'я вкладеної причини, як і в серверному
 * `JobProgressMessageResolver`.
 */
export function collectionRunErrorText(raw: string): string {
  const envelope = decode(raw);
  if (envelope === null) return keyedDetailsText(raw) ?? raw;

  return resolve(envelope) ?? raw;
}

/**
 * Подія синку довідника (`RegistrySyncJob`) пише деталі НЕ конвертом, а рядком `name=value; …`, де
 * `messageKey=` — ключ каталогу (AN-95: подія `codeModeManual` лишалась сирим `reason=codeModeManual`, а порада
 * «перейдіть в Auto» не діставалась читачеві).
 *
 * ⚠ Повертає `null`, коли ключа немає або цей файл його не знає: сирий рядок чесніший за вгаданий переклад.
 * Решта частин (`element=`) не губиться — вона називає, ПРО ЯКИЙ елемент подія. Частини `reason=`, `error=` і
 * хвіст дедупу (`key=…`) — службові й показані словами вже не потрібні.
 */
function keyedDetailsText(raw: string): string | null {
  if (!raw.includes('messageKey=')) return null;

  const params: Record<string, string> = {};
  let key: string | null = null;
  let element: string | null = null;

  for (const part of raw.split('; ')) {
    const eq = part.indexOf('=');
    if (eq <= 0) continue;

    const name = part.slice(0, eq);
    if (name === 'key') break;

    const value = part.slice(eq + 1);
    if (name === 'messageKey') key = value;
    // Службові частини в підстановки не йдуть: вони не плейсхолдери каталогу.
    else if (name !== 'reason' && name !== 'error') params[name] = value;
    if (name === 'element') element = part;
  }

  if (key === null || key.length === 0) return null;

  const text = render(key, params);
  if (text === null) return null;

  return element === null ? text : `${text} (${element})`;
}

interface Envelope {
  readonly k: string;
  readonly p?: Record<string, string>;
  readonly i?: Envelope;
}

function decode(raw: string): Envelope | null {
  if (!raw.startsWith('{')) return null;

  try {
    const parsed: unknown = JSON.parse(raw);
    return isEnvelope(parsed) ? parsed : null;
  } catch {
    return null;
  }
}

function isEnvelope(value: unknown): value is Envelope {
  if (typeof value !== 'object' || value === null) return false;

  const candidate = value as { k?: unknown; p?: unknown; i?: unknown };
  if (typeof candidate.k !== 'string' || candidate.k.length === 0) return false;
  if (candidate.p !== undefined && (typeof candidate.p !== 'object' || candidate.p === null)) return false;

  return candidate.i === undefined || isEnvelope(candidate.i);
}

function resolve(envelope: Envelope): string | null {
  const params: Record<string, string> = { ...envelope.p };

  if (envelope.i !== undefined) {
    const inner = resolve(envelope.i);
    if (inner === null) return null;
    params.message = inner;
  }

  return render(envelope.k, params);
}

function render(key: string, rawParams: Record<string, string>): string | null {
  // ✎ integ-row-label-messages: службовий ключ рядка (GUID) у текст журналу не потрапляє.
  const params = humanRowKeyParams(rawParams);
  switch (key) {
    case 'jobs.collectionRunReason':
      return t('jobs.collectionRunReason', params);
    case 'jobs.collectionSourceUnavailable':
      return t('jobs.collectionSourceUnavailable', params);
    case 'jobs.collectionSourceError':
      return t('jobs.collectionSourceError', params);
    case 'jobs.collectionSameTimestamp':
      return t('jobs.collectionSameTimestamp', params);
    case 'jobs.collectionPageLimit':
      return t('jobs.collectionPageLimit', params);
    case 'jobs.collectionUnitChanged':
      return t('jobs.collectionUnitChanged', params);
    case 'jobs.collectionTimeout':
      return t('jobs.collectionTimeout', params);
    case 'jobs.collectionCancelled':
      return t('jobs.collectionCancelled', params);
    case 'jobs.collectionRuleFailed':
      return t('jobs.collectionRuleFailed', params);
    case 'jobs.collectionRunFailed':
      return t('jobs.collectionRunFailed', params);
    case 'jobs.collectionRunFailedInternal':
      return t('jobs.collectionRunFailedInternal', params);
    case 'jobs.collectionRuleFailedKeyed':
      return t('jobs.collectionRuleFailedKeyed', params);
    case 'jobs.collectionSourceHttp':
      return t('jobs.collectionSourceHttp', params);
    case 'jobs.collectionSourceDatabase':
      return t('jobs.collectionSourceDatabase', params);
    case 'jobs.collectionSourceUnexpected':
      return t('jobs.collectionSourceUnexpected', params);
    case 'jobs.collectionCloseFailed':
      return t('jobs.collectionCloseFailed', params);
    case 'jobs.collectionCloseFailedInternal':
      return t('jobs.collectionCloseFailedInternal', params);
    case 'jobs.collectionAuthRefused':
      return t('jobs.collectionAuthRefused', params);
    case 'jobs.collectionAbandoned':
      return t('jobs.collectionAbandoned', params);
    // Подія журналу покриття `SourceDataRefused` (`CoverageEventsPanel`): атрибут,
    // інтервал і вкладена причина `jobs.collectionRunReason`.
    case 'coverageEvents.sourceDataRefused':
      return t('coverageEvents.sourceDataRefused', params);
    // Події журналу покриття від задач (`CoverageDetails`): згортка збору й синк подій
    // джерела. Ключі літералами — їх звіряє сторож `EndpointCoverageTests` із сідом.
    case 'coverageEvents.periodClosed':
      return t('coverageEvents.periodClosed', params);
    case 'coverageEvents.periodMissing':
      return t('coverageEvents.periodMissing', params);
    case 'coverageEvents.pointCeiling':
      return t('coverageEvents.pointCeiling', params);
    case 'coverageEvents.keptManual':
      return t('coverageEvents.keptManual', params);
    case 'coverageEvents.writeConflict':
      return t('coverageEvents.writeConflict', params);
    case 'coverageEvents.needsConfirmation':
      return t('coverageEvents.needsConfirmation', params);
    // F1-03: значення комірки збору відхилив обробник запису, решту полів записано.
    case 'coverageEvents.cellRejected':
      return t('coverageEvents.cellRejected', params);
    case 'coverageEvents.eventWriteFailed':
      return t('coverageEvents.eventWriteFailed', params);
    case 'coverageEvents.eventWritePartial':
      return t('coverageEvents.eventWritePartial', params);
    case 'coverageEvents.eventRowNotCreated':
      return t('coverageEvents.eventRowNotCreated', params);
    case 'coverageEvents.eventRemovalSourceEmpty':
      return t('coverageEvents.eventRemovalSourceEmpty', params);
    case 'coverageEvents.eventTemplateOverlap':
      return t('coverageEvents.eventTemplateOverlap', params);
    case 'coverageEvents.eventRemovalKeptManual':
      return t('coverageEvents.eventRemovalKeptManual', params);
    case 'coverageEvents.eventRemovalLimit':
      return t('coverageEvents.eventRemovalLimit', params);
    case 'coverageEvents.eventRemovalSheetSubmitted':
      return t('coverageEvents.eventRemovalSheetSubmitted', params);
    case 'coverageEvents.eventsTruncated':
      return t('coverageEvents.eventsTruncated', params);
    // D-464: стеля сторінок і як її підняти; зведена подія поданого аркуша; відкрита на момент закриття періоду;
    // початок події переїхав в інший період (рядок лишився).
    case 'coverageEvents.eventsTruncatedCap':
      return t('coverageEvents.eventsTruncatedCap', params);
    case 'coverageEvents.eventSheetLocked':
      return t('coverageEvents.eventSheetLocked', params);
    case 'coverageEvents.eventOpenAtPeriodClose':
      return t('coverageEvents.eventOpenAtPeriodClose', params);
    case 'coverageEvents.eventPeriodChanged':
      return t('coverageEvents.eventPeriodChanged', params);
    case 'coverageEvents.skippedDependency':
      return t('coverageEvents.skippedDependency', params);
    // D2-02: матеріалізація скінченого періоду — неповне покриття (число записано) і «немає даних».
    case 'coverageEvents.partialCoverage':
      return t('coverageEvents.partialCoverage', params);
    case 'coverageEvents.noData':
      return t('coverageEvents.noData', params);
    // I1-03: вікно чи джерело рядка змінилося, а нового числа немає — у комірці лишилося попереднє.
    case 'coverageEvents.rowWindowStale':
      return t('coverageEvents.rowWindowStale', params);
    default:
      return adapterRefusal(key, params);
  }
}

/**
 * Власна причина відмови адаптера з кодом каталогу — вкладена в
 * `jobs.collectionRunReason` (`CollectionRunner.Refused`): збирач більше не
 * зводить її до «джерело недоступне», а несе ключ і параметри адаптера.
 *
 * ⚠ Перелік — ключі, які адаптери збору кидають при читанні (`SqlDataSource`,
 * `PiSqlClientDataSource`, `PiWebApiDataSource`, `SourceUnitConverter`).
 * Невідомий ключ — `null`, і вся причина лишається сирим рядком: чесніше за
 * вгаданий переклад.
 *
 * ⛔ Повноту переліку стереже `AdapterRefusalClientKeysTests`
 * (Ecr.Architecture.Tests): ключ відмови адаптера без гілки тут дав би сирий
 * JSON на екрані прогону й журналу покриття (Y4-02, `elementNameAmbiguous`).
 */
function adapterRefusal(key: string, params: Record<string, string>): string | null {
  switch (key) {
    case 'err.ECR-INT-0422.timestampUnreadable':
      return t('err.ECR-INT-0422.timestampUnreadable', params);
    case 'err.ECR-INT-0422.timestampsOutOfOrder':
      return t('err.ECR-INT-0422.timestampsOutOfOrder', params);
    case 'err.ECR-INT-0422.elementNameAmbiguous':
      return t('err.ECR-INT-0422.elementNameAmbiguous', params);
    case 'err.ECR-INT-0422.queryKindNotConfigured':
      return t('err.ECR-INT-0422.queryKindNotConfigured', params);
    case 'err.ECR-INT-0422.sourceUnitMismatch':
      return t('err.ECR-INT-0422.sourceUnitMismatch', params);
    case 'err.ECR-INT-0404.sourcePathNotFound':
      return t('err.ECR-INT-0404.sourcePathNotFound', params);
    case 'err.ECR-INT-0502.credentialsRefused':
      return t('err.ECR-INT-0502.credentialsRefused', params);
    case 'err.ECR-INT-0502.piWebApiUnauthorized':
      return t('err.ECR-INT-0502.piWebApiUnauthorized', params);
    // PT-5: джерело із секретом у заголовку на http:// — збирач не шле секрет відкритим текстом.
    case 'err.ECR-INT-0502.piWebApiInsecureHttp':
      return t('err.ECR-INT-0502.piWebApiInsecureHttp', params);
    case 'err.ECR-INT-0503.sourcePathTooLong':
      return t('err.ECR-INT-0503.sourcePathTooLong', params);
    case 'err.ECR-INT-0503.queryNotConfigured':
      return t('err.ECR-INT-0503.queryNotConfigured', params);
    case 'err.ECR-INT-0503.connectionStringBroken':
      return t('err.ECR-INT-0503.connectionStringBroken', params);
    case 'err.ECR-INT-0503.endpointForbidden':
      return t('err.ECR-INT-0503.endpointForbidden', params);
    // SRC-1: адреса PI SQL Client називає драйвер ODBC чи DSN поза білим списком — з'єднання не виконується.
    case 'err.ECR-INT-0503.endpointDriverNotAllowed':
      return t('err.ECR-INT-0503.endpointDriverNotAllowed', params);
    case 'err.ECR-INT-0503.connectFailed':
      return t('err.ECR-INT-0503.connectFailed', params);
    // P-1126-SRCCRED (H2): з логіном і паролем нетранспортна відмова відкриття не повторюється й не перемикає адресу.
    case 'err.ECR-INT-0503.connectFailedNoRetry':
      return t('err.ECR-INT-0503.connectFailedNoRetry', params);
    case 'err.ECR-INT-0503.sourceMissing':
      return t('err.ECR-INT-0503.sourceMissing', params);
    case 'err.ECR-INT-0503.currentValueUnreadable':
      return t('err.ECR-INT-0503.currentValueUnreadable', params);
    case 'err.ECR-INT-0503.piWebApiErrorStatus':
      return t('err.ECR-INT-0503.piWebApiErrorStatus', params);
    case 'err.ECR-INT-0503.piWebApiTimeout':
      return t('err.ECR-INT-0503.piWebApiTimeout', params);
    case 'err.ECR-INT-0503.piWebApiResponseTooLarge':
      return t('err.ECR-INT-0503.piWebApiResponseTooLarge', params);
    case 'err.ECR-INT-0503.controlCharacterInName':
      return t('err.ECR-INT-0503.controlCharacterInName', params);
    // AN-95: подія синку довідника «елемент не створено» (`RegistrySyncPlanner.CodeModeManualKey`): ключ приходить у
    // `Details` рядком `messageKey=…` (`keyedDetailsText`), а не конвертом. Не відмова адаптера, тому лише тут.
    case 'err.ECR-REG-0422.codeModeManualNoAutoCreate':
      return t('err.ECR-REG-0422.codeModeManualNoAutoCreate', params);
    default:
      return null;
  }
}
