import { t } from '@/shared/i18n';
import { periodNameOfKinds } from '@/features/documents/documentPeriod';
import { humanRowKeyParams } from '@/features/grid/rowKeyText';

/**
 * The text of a collection run reason (`itg.CollectionRun.ErrorMessage`) in the interface
 * language (audit U12).
 *
 * ⛔ The collector writes the reason as an ENVELOPE — a catalog key, parameters and a nested
 * reason (`JobProgressMessageEnvelope`, `Q-326`: `{"k":…,"p":{…},"i":{…}}`),
 * — because the reader's language is unknown at write time. Showing it raw would mean
 * JSON on screen; showing the server's finished sentence — Ukrainian on an English
 * interface (this is how it was before U12).
 *
 * ⚠ A string that is NOT an envelope (runs before U12, an authentication refusal,
 * an abandoned run) is returned as is: it is already text, and the database has no other.
 * Likewise — an envelope with a key this file does not know (a newer server): the raw
 * string is more honest than a guessed translation.
 *
 * ⚠ Keys are LITERALS in `render`, not `t(envelope.k)`: this way the
 * `EndpointCoverageTests` guard sees each one and checks it against `09-seed.sql`.
 * `{message}` is the reserved name of the nested reason, as in the server
 * `JobProgressMessageResolver`.
 *
 * @param periodKinds `PeriodKind` of the projects an event of the coverage journal is about: a period key in its text is then
 * said by its name, as in the column of the period.
 */
export function collectionRunErrorText(raw: string, periodKinds?: readonly string[]): string {
  const envelope = decode(raw);
  if (envelope === null) return keyedDetailsText(raw) ?? raw;

  return resolve(envelope, periodKinds) ?? raw;
}

/** The parameters that name periods, as on the server (`KindedPeriodParameters`), and the ends of a span of them. */
const PeriodParams: readonly string[] = ['period', 'periodKey', 'periods', 'month', 'months', 'from', 'to'];

/** A period key (`202603`) in a list; not the number of the others (`(+202603)`) and not a part of a date. */
const PeriodKeyInText = /(?<![\d+.:-])\d{6}(?![\d.:-])/g;

function withPeriodNames(params: Record<string, string>, kinds: readonly string[]): Record<string, string> {
  const named = { ...params };
  for (const name of PeriodParams) {
    const value = named[name];
    if (value !== undefined) named[name] = value.replace(PeriodKeyInText, (key) => periodNameOfKinds(Number(key), kinds));
  }

  return named;
}

/** The text is not from the catalog: it is shown in the words it was recorded with, whatever the language of the reader. */
export function isRecordedText(raw: string): boolean {
  return collectionRunErrorText(raw) === raw;
}

/**
 * The reference sync event (`RegistrySyncJob`) writes details NOT as an envelope but as a string `name=value; …`, where
 * `messageKey=` is the catalog key (AN-95: the `codeModeManual` event stayed a raw `reason=codeModeManual`, and the advice
 * "switch to Auto" did not reach the reader).
 *
 * ⚠ Returns `null` when there is no key or this file does not know it: the raw string is more honest than a guessed translation.
 * The other parts (`element=`) are not lost — it names WHICH element the event is about. The parts `reason=`, `error=` and
 * the dedup tail (`key=…`) are service parts and no longer need to be shown in words.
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
    // Service parts do not go into substitutions: they are not catalog placeholders.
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

function resolve(envelope: Envelope, periodKinds?: readonly string[]): string | null {
  const params = periodKinds === undefined ? { ...envelope.p } : withPeriodNames({ ...envelope.p }, periodKinds);

  if (envelope.i !== undefined) {
    const inner = resolve(envelope.i, periodKinds);
    if (inner === null) return null;
    params.message = inner;
  }

  return render(envelope.k, params);
}

function render(key: string, rawParams: Record<string, string>): string | null {
  // ✎ integ-row-label-messages: the service row key (GUID) does not get into the log text.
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
    // The coverage log event `SourceDataRefused` (`CoverageEventsPanel`): attribute,
    // interval and the nested reason `jobs.collectionRunReason`.
    case 'coverageEvents.sourceDataRefused':
      return t('coverageEvents.sourceDataRefused', params);
    // Coverage log events from jobs (`CoverageDetails`): collection roll-up and source event
    // sync. Keys are literals — the `EndpointCoverageTests` guard checks them against the seed.
    case 'coverageEvents.periodClosed':
      return t('coverageEvents.periodClosed', params);
    case 'coverageEvents.periodMissing':
      return t('coverageEvents.periodMissing', params);
    case 'coverageEvents.pointCeiling':
      return t('coverageEvents.pointCeiling', params);
    case 'coverageEvents.keptManual':
      return t('coverageEvents.keptManual', params);
    // F109: several cells of a table, told in one line.
    case 'coverageEvents.keptManualCells':
      return t('coverageEvents.keptManualCells', params);
    case 'coverageEvents.writeConflict':
      return t('coverageEvents.writeConflict', params);
    case 'coverageEvents.needsConfirmation':
      return t('coverageEvents.needsConfirmation', params);
    // F1-03: the collection cell value was rejected by the write handler, the other fields were written.
    case 'coverageEvents.cellRejected':
      return t('coverageEvents.cellRejected', params);
    // Documents the values could not be written into: the first of them, how many, the code.
    case 'coverageEvents.documentsNotWritten':
      return t('coverageEvents.documentsNotWritten', params);
    // A submitted or approved month shows the cell: the value waits until that month is returned to work.
    case 'coverageEvents.doubleMapping':
      return t('coverageEvents.doubleMapping', params);
    case 'coverageEvents.approvedMonth':
      return t('coverageEvents.approvedMonth', params);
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
    // D-464: the page ceiling and how to raise it; a summary event of a submitted sheet; open at the moment the period closed;
    // the event start moved to another period (the row stayed).
    case 'coverageEvents.eventsTruncatedCap':
      return t('coverageEvents.eventsTruncatedCap', params);
    case 'coverageEvents.eventSheetLocked':
      return t('coverageEvents.eventSheetLocked', params);
    case 'coverageEvents.eventOpenAtPeriodClose':
      return t('coverageEvents.eventOpenAtPeriodClose', params);
    case 'coverageEvents.eventPeriodChanged':
      return t('coverageEvents.eventPeriodChanged', params);
    // Two events with the same start on the same equipment; one event with two rows.
    case 'coverageEvents.eventsSameStart':
      return t('coverageEvents.eventsSameStart', params);
    case 'coverageEvents.eventTwoRows':
      return t('coverageEvents.eventTwoRows', params);
    // The filters of all templates that have the event reject it: its row is not updated any more.
    case 'coverageEvents.eventNoTemplateTakes':
      return t('coverageEvents.eventNoTemplateTakes', params);
    case 'coverageEvents.eventsNoTemplateTakes':
      return t('coverageEvents.eventsNoTemplateTakes', params);
    case 'coverageEvents.skippedDependency':
      return t('coverageEvents.skippedDependency', params);
    // D2-02: materialization of a finished period — incomplete coverage (a number was written) and "no data".
    case 'coverageEvents.partialCoverage':
      return t('coverageEvents.partialCoverage', params);
    case 'coverageEvents.noData':
      return t('coverageEvents.noData', params);
    // I1-03: the row's window or source changed and there is no new number — the previous one stayed in the cell.
    case 'coverageEvents.rowWindowStale':
      return t('coverageEvents.rowWindowStale', params);
    default:
      return adapterRefusal(key, params);
  }
}

/**
 * The adapter's own refusal reason with a catalog code — nested in
 * `jobs.collectionRunReason` (`CollectionRunner.Refused`): the collector no longer
 * reduces it to "source unavailable", but carries the adapter's key and parameters.
 *
 * ⚠ The list is the keys that collection adapters throw while reading (`SqlDataSource`,
 * `PiSqlClientDataSource`, `PiWebApiDataSource`, `SourceUnitConverter`).
 * An unknown key — `null`, and the whole reason stays a raw string: more honest than a
 * guessed translation.
 *
 * ⛔ The completeness of the list is guarded by `AdapterRefusalClientKeysTests`
 * (Ecr.Architecture.Tests): an adapter refusal key without a branch here would give raw
 * JSON on the run screen and in the coverage log (Y4-02, `elementNameAmbiguous`).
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
      // The code of the unit, as in `MessageNames.NameOf`; a reason stored before has only the number.
      return t('err.ECR-INT-0422.sourceUnitMismatch', {
        ...params,
        ...(params['declaredUnitCode'] ? { declaredUnitId: params['declaredUnitCode'] } : {}),
      });
    case 'err.ECR-INT-0404.sourcePathNotFound':
      return t('err.ECR-INT-0404.sourcePathNotFound', params);
    case 'err.ECR-INT-0502.credentialsRefused':
      return t('err.ECR-INT-0502.credentialsRefused', params);
    case 'err.ECR-INT-0502.piWebApiUnauthorized':
      return t('err.ECR-INT-0502.piWebApiUnauthorized', params);
    // PT-5: a source with a secret in a header over http:// — the collector does not send the secret in clear text.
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
    // SRC-1: a PI SQL Client address names an ODBC driver or a DSN outside the allow list — the connection is not made.
    case 'err.ECR-INT-0503.endpointDriverNotAllowed':
      return t('err.ECR-INT-0503.endpointDriverNotAllowed', params);
    case 'err.ECR-INT-0503.connectFailed':
      return t('err.ECR-INT-0503.connectFailed', params);
    case 'err.ECR-INT-0503.signInDropped':
      return t('err.ECR-INT-0503.signInDropped', params);
    // P-1126-SRCCRED (H2): with a login and password a non-transport open failure is not retried and does not switch the address.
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
    // AN-95: the reference sync event "element not created" (`RegistrySyncPlanner.CodeModeManualKey`): the key arrives in
    // `Details` as the string `messageKey=…` (`keyedDetailsText`), not as an envelope. Not an adapter refusal, so only here.
    case 'err.ECR-REG-0422.codeModeManualNoAutoCreate':
      return t('err.ECR-REG-0422.codeModeManualNoAutoCreate', params);
    default:
      return null;
  }
}
