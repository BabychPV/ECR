import { EcrApiError } from '@/api/client';
import { hasText, t } from '@/shared/i18n';
import { formatPeriodKey } from '@/shared/format/periodKey';

/**
 * What of a server failure CAN be shown to a person.
 *
 * ⛔ Human decision: "remove Ukrainian — it must depend on the selected
 * language". The product has three languages (`D-95`: en, ru, kz), Ukrainian is not among them
 * at all — yet server sentences were written in it.
 *
 * ⛔ **The distinguishing key is the presence of `messageKey`, not the text language.**
 * Determining a string's language by heuristics (Cyrillic? length?) would mean guessing:
 * Russian catalog text is also Cyrillic, and Kazakh even more so.
 * The server instead says it directly: if the response has `messageKey`, then `detail`
 * is ALREADY built from the catalog in the user's language (`ExceptionHandlingMiddleware
 * .ResolveGenericMessageAsync`), and it can be shown. If there is no `messageKey`
 * — `detail` is raw, written by a developer, and must not be shown.
 *
 * ⚠ As of 2026-09-20 there are 63 such "catalog" throws — the main paths (login,
 * lockout, password change, document access, submit/approve/
 * reject/return, document and row creation, periods, the 500).
 * The remaining ~382 are being translated in the background, and until then they simply lose
 * the detail rather than show a foreign language.
 *
 * ⚠ `title` is shown ALWAYS: it comes from the catalog anyway, which is guaranteed by
 * the server guard `ErrorTitleCatalogTests`. That is, the user is never
 * left without the problem name — only the specifics are lost where they have not yet
 * been translated.
 */
export interface ProblemText {
  /** Problem name — always from the catalog, always shown. */
  readonly title: string;

  /**
   * Detail that CAN be shown: localized by the server.
   *
   * ⚠ `null` means «there is a detail, but in a foreign language» OR «there is no detail» —
   * and for the screen that is the same thing: show nothing.
   */
  readonly detail: string | null;

  /** Stable failure code; `null` — the error is not from our API. */
  readonly code: string | null;

  /** Correlation identifier for support; `null` — same. */
  readonly correlationId: string | null;

  /**
   * The raw server sentence that we did NOT show.
   *
   * ⛔ Not for the screen. Exists so the detail does not vanish without a trace: the developer
   * sees it in diagnostics, the user does not.
   */
  readonly suppressed: string | null;
}

/**
 * Whether `detail` may be shown to a person.
 *
 * Two cases, and both are a verifiable property, not a guess about language:
 *
 * 1. **`messageKey` in the response.** The server built `detail` from the catalog in the user's
 *    language (`ExceptionHandlingMiddleware.ResolveGenericMessageAsync`).
 *
 * 2. **`status === 0` — the failure was composed BY THE CLIENT ITSELF**, there was no HTTP response
 *    at all (`RenderErrorScreen`: broken render, stale chunk). Their
 *    text is English and written as a LITERAL on purpose: in exactly these cases
 *    the catalog may be unavailable, and consulting it would yield `⟦…⟧` instead of
 *    an explanation (analysis — in the comment of `RenderErrorScreen.tsx`). Hiding them
 *    would leave «the screen did not show» without any technical detail —
 *    exactly what that component was written against.
 *
 * ⛔ `status === 0` is not a clever flag but the only property by which a
 * client failure differs from a server one: it has no response code,
 * because there is no response itself.
 */
function mayShowDetail(error: EcrApiError): boolean {
  if (error.problem.status === 0) return true;

  const key = error.problem.extensions2?.['messageKey'];

  return typeof key === 'string' && key.length > 0;
}

/**
 * A title that arrived as a KEY, not as text.
 *
 * ⛔ There is one such case, and it is not an error: a `401` without a body is born on the
 * CLIENT (`api/client.ts`, redirect to login), and `shared/i18n` itself imports
 * `apiFetchIfChanged` from that same file — calling `t()` there would close a module
 * cycle. So the client puts the key, and the display layer resolves it.
 *
 * ⚠ The key's shape is checked with a REGEX, not by trying `t()`: a missing key
 * `t()` returns marked (`⟦…⟧`), so «try and see» would turn
 * any human title into a marked key on screen. Server titles
 * are sentences with spaces and do not match this shape.
 */
const CatalogKey = /^err\.[A-Za-z0-9.-]+$/;

function titleOf(problem: EcrApiError['problem']): string {
  if (CatalogKey.test(problem.title)) return t(problem.title);

  // ⛔ X5-02: a title equal to the code itself is a sign the server did NOT read the catalog
  // (temporary DB failure — the catalog lives in it too; read failure). Then the title is taken from the
  // client's own catalog: first `<messageKey>.title`, then `err.<code>`. Without this,
  // 503 `databaseBusy` showed the person «ECR-SYS-0503» instead of the problem name.
  // ⚠ Only via `hasText`: a missing key would give `⟦…⟧`, worse than the code.
  if (problem.title === problem.errorCode) {
    const key = messageKeyOf(problem);
    const titleKey = key === null ? null : `${key}.title`;
    if (titleKey !== null && hasText(titleKey)) return t(titleKey);
    const codeKey = `err.${problem.errorCode}`;
    if (hasText(codeKey)) return t(codeKey);
  }

  return problem.title;
}

function messageKeyOf(problem: EcrApiError['problem']): string | null {
  const key = problem.extensions2?.['messageKey'];
  return typeof key === 'string' && key.length > 0 ? key : null;
}

/**
 * Detail from the client's own catalog — when the server marked the failure with a key
 * but did NOT send a detail (X5-02: temporary DB failure or catalog read failure).
 *
 * ⚠ Substitutions — from the same response extensions (strings and numbers) that the
 * server resolver takes. No key in the catalog — no detail (`null`), not `⟦…⟧`.
 */
function catalogDetailOf(problem: EcrApiError['problem']): string | null {
  const key = messageKeyOf(problem);
  if (key === null || !hasText(key)) return null;

  const params: Record<string, string | number> = {};
  const kind = problem.extensions2?.['periodKind'];
  for (const [name, value] of Object.entries(problem.extensions2 ?? {})) {
    // The periods and the rows a sentence names, as on the server (`WithLocalizedPeriods`, `RowKeyText.ListOf`).
    if (KindedPeriods.has(name) && typeof value === 'string' && typeof kind === 'string') {
      params[name] = value.replace(PeriodKeyInList, (key) => formatPeriodKey(Number(key), kind) || key);
      continue;
    }
    if (name === 'rowKeys' && Array.isArray(value)) {
      params[name] = rowKeysText(value.map(String));
      continue;
    }
    if (name !== 'messageKey' && (typeof value === 'string' || typeof value === 'number')) {
      // Period key (`202601`) shown to a person as a month name, as on the server (`WithLocalizedPeriods`).
      params[name] = name === 'sourcePeriodKey' ? formatPeriodKey(Number(value), typeof kind === 'string' ? kind : undefined) || value : value;
    }
  }

  // The name of a sheet, a table or a column stands in the sentence instead of its code, as on the server (`MessageNames`).
  for (const [code, name] of Object.entries(NameOf)) {
    const text = params[name];
    if (code in params && typeof text === 'string' && text.trim() !== '') params[code] = text;
  }

  // The name of a right beside its code, as on the server (`WithLocalizedPermission`).
  const right = params['permission'];
  if (typeof right === 'string' && hasText(`permission.${right}`)) params['permission'] = `${t(`permission.${right}`)} (${right})`;

  return t(key, params);
}

/** The names under which a refusal may put the keys of periods into its text, as on the server (`KindedPeriodParameters`). */
const KindedPeriods: ReadonlySet<string> = new Set(['periods', 'periodKey', 'period', 'month', 'months']);

/** A period key (`202603`) in a list; not the number of the others (`(+202603)`). */
const PeriodKeyInList = /(?<![\d+])\d{6}(?!\d)/g;

/** The key of a row a person added: 24 or more hexadecimal digits that say nothing to anybody. */
const OpaqueRowKey = /^[0-9a-f]{24,}$/i;

/** How many items of a list a sentence names; the others are counted (`MessageNames.MaxListed`). */
const MaxListed = 20;

/** Row keys as a part of a sentence; of the keys nobody can read one is named "(added by a user)", the others are counted. */
function rowKeysText(keys: readonly string[]): string {
  const opaque = keys.findIndex((key) => OpaqueRowKey.test(key));
  const named = keys
    .filter((key, index) => index === opaque || !OpaqueRowKey.test(key))
    .slice(0, MaxListed)
    .map((key) => (OpaqueRowKey.test(key) ? t('row.addedByUser') : key));
  const others = keys.length - named.length;
  return named.join(', ') + (others > 0 ? ` … (+${String(others)})` : '');
}

const NameOf: Readonly<Record<string, string>> = {
  sheetDefId: 'sheetName',
  sheetCode: 'sheetName',
  tableDefId: 'tableName',
  tableCode: 'tableName',
  columnDefId: 'columnName',
  columnCode: 'columnName',
  sheets: 'sheetNames',
  months: 'sheetMonths',
  headerFieldCodes: 'headerFieldNames',
  projectId: 'projectName',
  documentId: 'documentKey',
};

/**
 * Splits a failure into what to show and what to hide.
 *
 * ⚠ One function for all three presentations (`ErrorAlert`, `AsyncBoundary`,
 * `showApiError`). Three copies of this rule would mean that in one of them
 * a bare `error.message` would sooner or later remain — and that is where Ukrainian
 * would survive to production.
 */
export function problemText(error: unknown): ProblemText {
  if (!(error instanceof EcrApiError)) {
    /*
     * ⚠ Not `String(error)` to the screen: everything that is not our own
     * failure ends up here — `TypeError`, a network error, text from a foreign library.
     * None of it is translated or meant for a person.
     */
    return {
      title: t('state.errorTitle'),
      detail: null,
      code: null,
      correlationId: null,
      suppressed: error === null || error === undefined ? null : String(error),
    };
  }

  const raw = error.problem.detail ?? null;
  const fromCatalog = mayShowDetail(error);

  return {
    title: titleOf(error.problem),
    detail: fromCatalog ? (raw ?? catalogDetailOf(error.problem)) : null,
    code: error.problem.errorCode,
    correlationId: error.problem.correlationId,
    suppressed: fromCatalog ? null : raw,
  };
}

/**
 * Background job failure text — by CODE, from the catalog (`X-04`).
 *
 * ⛔ Not `JobStatus.error`. That string is `ex.Message` from the server
 * (`FinishAsync(..., errorMessage: ex.Message, ...)`): a developer's Ukrainian
 * sentence or even DBMS text («Violation of PRIMARY KEY…»). It lived
 * on screen next to the localized title — so the English interface
 * showed two reasons for one failure, and one of them in a foreign language.
 *
 * ⚠ The fallback text comes from the caller, not a generic one: «export failed»
 * says more than «error», and an unknown code (the server added a new one, the string is not yet in
 * the catalog) must not turn into `⟦err.…⟧`.
 */
export function errorCodeText(code: string | null | undefined, fallback: string): string {
  if (code === null || code === undefined || code === '') return fallback;

  const key = `err.${code}`;

  return hasText(key) ? t(key) : fallback;
}

/**
 * Puts the hidden detail into diagnostics.
 *
 * ⛔ `console.debug`, not `warn`/`error`: this is not a breakage but an expected
 * transition state — the server has not yet translated this throw. The `warn` level would train
 * people to ignore warnings, of which there are hundreds.
 *
 * ⚠ Called from the DISPLAY side, not from `problemText`: a pure function that
 * can safely be called in render must not write to the console on every
 * repaint.
 */
export function logSuppressedDetail(shown: ProblemText): void {
  if (shown.suppressed === null) return;

  // ⚠ Without `eslint-disable`: there is no `no-console` rule in the config, and
  // a suppression that suppresses nothing only spoils the suppression counter
  // (`shared/__tests__/lintRules.test.ts` watches their count).
  console.debug('[ecr] failure detail not shown (no messageKey):', {
    code: shown.code,
    correlationId: shown.correlationId,
    detail: shown.suppressed,
  });
}
