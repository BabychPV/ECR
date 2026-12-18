import type { DocumentTableDto } from '@/api/types';
import type { CalculationIssue, CalculationIssueTableHint } from '@/features/calculationIssues/api';
import { copyFieldsOf } from '@/features/documents/sheetCopies/sheetCopyTypes';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';

/**
 * Селектор банера над сіткою: панель «Calculation results» веде сюди посиланням «not calculated: N rows» (✎ 10.11).
 * ⚠ Не `id` на `Alert`: Mantine сам дає тілу `<id>-body`, і це перекрило б `document-unmatched-rows-body` згортання.
 */
// ✎ b14 doc-notices-compact: над сіткою тепер СМУГА (`document-calc-strip`, перша в порядку документа) — фокус іде на її
// «Details»; панель місяця лишається запасним збігом (вона всередині «Technical details»).
export const UnmatchedRowsBannerSelector = '[data-testid="document-calc-strip"], [data-testid="document-calc-issues"]';

/** Вид проблеми рядка, що його відхилило правило категорії (✎ 10.11, doc 95). */
export const CategoryRuleRejectedKind = 'CategoryRuleRejected';

/** Вид проблеми рядка, який правило закрило, але формулам бракує входів — жодного результату (AN-164). */
export const MissingInputsKind = 'MissingInputs';

/** B66: вихід методики рядка без результату через помилку (`#VALUE`, `#ARG`…) — одна проблема на рядок. */
export const StepErrorKind = 'StepError';

/** B66: рядки, відсіяні фільтром активності (D-425) — ОДИН підсумок на таблицю з кількістю (`affectedCount`). */
export const RowInactiveKind = 'RowInactive';

/** Колонка, яку треба заповнити, щоб рядок порахувався. */
export interface MissingColumnRef {
  readonly code: string;
  readonly name: string;
  /**
   * AN-164b: `false` — це не колонка таблиці, а вхід формули, якого серед колонок немає (сервер дає порожній заголовок);
   * підпис — «вхідні дані «код»», переходу на комірку немає.
   */
  readonly column: boolean;
}

/**
 * ✎ fx-live-b70-meds: заголовок місячної колонки — «January · Jan»: назва й скорочення того самого слова. У тексті
 * «Fill in: …» це читалось як повтор, тому скорочення, що є початком назви, відкидається («Running hours (h) · Oct» лишається).
 */
export function collapseShortName(name: string): string {
  const match = /^(.+?) · ([^·]+)$/.exec(name);
  if (match === null) return name;
  const [, full = '', short = ''] = match;

  return short.length > 0 && full.toLowerCase().startsWith(short.toLowerCase()) ? full : name;
}

/** AN-164b: колонки до заповнення без повторів коду; вхід поза колонками — підписом каталогу, а не кодом. */
function missingColumnsOf(columns: CalculationIssue['columns']): readonly MissingColumnRef[] {
  const seen = new Set<string>();
  const result: MissingColumnRef[] = [];
  for (const column of columns ?? []) {
    const key = column.code.toLowerCase();
    if (seen.has(key)) continue;
    seen.add(key);
    const name = collapseShortName(localized(column.nameL10n));
    result.push(
      name === ''
        ? { code: column.code, name: t('document.missingInputRows.argument', { code: column.code }), column: false }
        : { code: column.code, name, column: true },
    );
  }

  return result;
}

/** Один рядок без правила (або відхилений правилом категорії) в групі таблиці. */
export interface UnmatchedRowRef {
  readonly rowKey: string;
  readonly rowNumber: number;
  /** Значення рядка в колонках підказки (порядок `hint.columns`, `''` — порожньо); `null` — підказки немає. */
  readonly currentValues: readonly string[] | null;
  /** ✎ 10.11: правило методології, що закрило відхилений рядок; `null` — не відхилений або невідоме. */
  readonly ruleCode: string | null;
  /** ✎ 10.11: порожні колонки відхиленого рядка, які треба заповнити; порожньо — назвати нічого. */
  readonly missingColumns: readonly MissingColumnRef[];
  /**
   * B66: перший вихід без результату (`step` — код виходу), код помилки й кількість таких виходів (`StepError`).
   * ✎ D-565: `trace` — чи записав ПРОГІН проблеми кроки її методології (`Recorded` — крок, що впав, можна відкрити;
   * `NotRecorded` — трасування було вимкнено; `null` — невідомо); `methodologyId` — для переходу до прапора;
   * `monthNumber` — місяць прогону (річна розкладка).
   */
  readonly stepError: {
    readonly step: string;
    readonly error: string;
    readonly failedSteps: number;
    readonly trace: TraceState;
    readonly methodologyId: number | null;
    readonly monthNumber: number | null;
  } | null;
}

/** ✎ D-565: чи записав прогін кроки методології рядка. */
export type TraceState = 'Recorded' | 'NotRecorded' | null;

/** ✎ D-565: методологія, чиї кроки прогін не записав (група StepError). */
export interface TraceOffMethodology {
  readonly methodologyId: number;
  readonly code: string | null;
}

function traceStateOf(value: string | null | undefined): TraceState {
  return value === 'Recorded' || value === 'NotRecorded' ? value : null;
}

/** Що приймають правила методологій таблиці (UAT 08.11 b3). */
export interface UnmatchedTableHint {
  /** Назви колонок, які згадують правила. */
  readonly columns: readonly string[];
  /** Допустимі варіанти — вже текстом («0903» або «Col A = x · Col B = y» для кількох колонок). */
  readonly options: readonly string[];
  /** Назви методологій (код — лише коли назви немає). */
  readonly methodologies: readonly string[];
  /**
   * ✎ integ-ms-script-rules: текст умови скрипта, з якої правил не виведено (не рівності), — чесне «умову не розпізнано»
   * замість переліку значень; `null` — перелік з правил.
   */
  readonly unrecognizedCondition: string | null;
}

/** Рядки без правила однієї таблиці документа (D14 + AN-69, UAT 08.11 b1). */
export interface UnmatchedTableGroup {
  /** Стабільний ключ групи: код таблиці + копія аркуша. */
  readonly key: string;
  /** Назва аркуша (копії — її власна назва); порожньо — таблиці серед таблиць документа немає. */
  readonly sheetName: string;
  /** Назва таблиці; без таблиці в документі — її код. */
  readonly tableName: string;
  /** Екземпляр таблиці для переходу; `null` — таблиці в документі за цей період немає, перейти нікуди. */
  readonly tableInstanceId: number | null;
  /** Методологія прив'язки (перша відома серед рядків групи); `null` — невідома. */
  readonly methodologyCode: string | null;
  /** Що приймають правила; `null` — сервер підказки не дав (немає правил з колонками таблиці чи колонка прихована). */
  readonly hint: UnmatchedTableHint | null;
  /** Рядки за зростанням номера, без повторів ключа. */
  readonly rows: readonly UnmatchedRowRef[];
  /**
   * ✎ 10.11: рядкам правило підійшло, але їх не пораховано (відхилені правилом категорії або, з AN-164, без входів
   * формул), а не «без правила»: причина — правило й колонки, які треба заповнити.
   */
  readonly rejected: boolean;
  /** AN-164: правило підійшло, але формулам бракує входів (`MissingInputs`); `rejected` теж `true`. */
  readonly missingInputs: boolean;
  /** B66: рядки з помилкою кроку методики (`StepError`); рядок несе крок і код. */
  readonly stepError: boolean;
  /**
   * ✎ D-565: методології групи StepError, чиї кроки прогін НЕ записав (трасування вимкнено) — про них панель каже, що
   * кроку, який упав, не видно, і хто може ввімкнути трасування. Порожньо — таких немає.
   */
  readonly traceOff: readonly TraceOffMethodology[];
  /**
   * B66: підсумок рядків, відсіяних фільтром активності (`RowInactive`): `rows` порожній (поштучно не показуємо — у Land
   * це виключення за задумом), кількість — `inactiveCount`.
   */
  readonly inactive: boolean;
  /** B66: скільки рядків таблиці відсіяно фільтром активності; 0 — не підсумок. */
  readonly inactiveCount: number;
}

/**
 * Групує рядки без правила за таблицею (і аркушем) у порядку аркушів і таблиць документа.
 *
 * ⛔ Повтори «1 (S01), 2 (S02), 1 (S01)…» старого банера — це ОДНАКОВІ ключі рядків РІЗНИХ таблиць, зведені в один
 * рядок без назви таблиці. Тут ключ групи — таблиця (код + копія аркуша), а рядок у групі — унікальний `rowKey`.
 *
 * ⚠ Проблема таблиці, якої в переліку таблиць документа немає (таблиця прихована чи прибрана з шаблону), лишається
 * у списку з кодом таблиці замість назви й без переходу — сховати її означало б показати меншу кількість, ніж є.
 *
 * ✎ UAT 08.11 b3: підказка таблиці (`hints`, з тієї ж відповіді сервера) — допустимі значення колонок правил; варіант
 * однієї колонки — саме значення, кількох — «Колонка = значення» через « · », колонка без обмеження пропускається.
 */
export function groupUnmatchedRows(
  issues: readonly CalculationIssue[],
  tables: readonly DocumentTableDto[],
  hints: readonly CalculationIssueTableHint[] = [],
): readonly UnmatchedTableGroup[] {
  const tableOf = new Map<string, DocumentTableDto>();
  for (const table of tables) tableOf.set(groupKey(table.tableCode, copyFieldsOf(table).sheetCopyId), table);
  const hintOf = new Map<string, CalculationIssueTableHint>();
  for (const hint of hints) hintOf.set(groupKey(hint.tableCode, hint.sheetCopyId ?? null), hint);

  const byKey = new Map<
    string,
    {
      table: DocumentTableDto | undefined;
      code: string;
      methodology: string | null;
      rejected: boolean;
      missingInputs: boolean;
      stepError: boolean;
      inactive: boolean;
      inactiveCount: number;
      tableKey: string;
      rows: Map<string, UnmatchedRowRef>;
      traceOff: Map<number, TraceOffMethodology>;
    }
  >();
  for (const issue of issues) {
    const tableKey = groupKey(issue.tableCode, issue.sheetCopyId ?? null);
    // ✎ 10.11: відхилені правилом категорії — окремою групою тієї ж таблиці: причина й дія інші, ніж у «без правила».
    // AN-164: рядки без входів формул — своєю групою з тією ж формою рядка (правило й колонки, які треба заповнити).
    const missingInputs = issue.kind === MissingInputsKind;
    const rejected = missingInputs || issue.kind === CategoryRuleRejectedKind;
    // B66: помилки кроків і підсумок неактивних — своїми групами тієї ж таблиці (причина й дія інші).
    const stepError = issue.kind === StepErrorKind;
    const inactive = issue.kind === RowInactiveKind;
    const key = inactive
      ? `${tableKey}!inactive`
      : stepError
        ? `${tableKey}!steps`
        : missingInputs
          ? `${tableKey}!inputs`
          : rejected
            ? `${tableKey}!rejected`
            : tableKey;
    let group = byKey.get(key);
    if (group === undefined) {
      group = {
        table: tableOf.get(tableKey),
        code: issue.tableCode,
        methodology: null,
        rejected,
        missingInputs,
        stepError,
        inactive,
        inactiveCount: 0,
        tableKey,
        rows: new Map(),
        traceOff: new Map(),
      };
      byKey.set(key, group);
    }
    const trace = stepError ? traceStateOf(issue.traceSteps) : null;
    if (trace === 'NotRecorded' && issue.methodologyId !== null && issue.methodologyId !== undefined) {
      group.traceOff.set(issue.methodologyId, {
        methodologyId: issue.methodologyId,
        code: issue.methodologyCode ?? null,
      });
    }
    group.methodology ??= issue.methodologyCode ?? null;
    if (inactive) {
      // Підсумок таблиці: кількість із сервера. Рік (YearWithMonthColumns) — по підсумку на місяць для ТИХ САМИХ рядків
      // річного аркуша: беремо найбільший (найгірший місяць), сума рахувала б той самий рядок по разу на місяць.
      group.inactiveCount = Math.max(group.inactiveCount, issue.affectedCount ?? 1);
      continue;
    }
    if (!group.rows.has(issue.rowKey)) {
      group.rows.set(issue.rowKey, {
        rowKey: issue.rowKey,
        rowNumber: issue.rowNumber,
        currentValues: rejected ? null : (issue.currentValues ?? null),
        ruleCode: rejected ? (issue.ruleCode ?? null) : null,
        missingColumns: rejected ? missingColumnsOf(issue.columns) : [],
        stepError: stepError
          ? {
              step: issue.stepCode ?? '?',
              error: issue.errorCode ?? '?',
              failedSteps: Math.max(1, issue.affectedCount ?? 1),
              trace,
              methodologyId: issue.methodologyId ?? null,
              monthNumber: issue.monthNumber ?? null,
            }
          : null,
      });
    }
  }

  const order = (table: DocumentTableDto | undefined): readonly [number, number, number] =>
    table === undefined
      ? [Number.MAX_SAFE_INTEGER, Number.MAX_SAFE_INTEGER, Number.MAX_SAFE_INTEGER]
      : [table.sheetOrdinal, table.copyOrdinal, table.tableOrdinal];

  return [...byKey.entries()]
    .sort(([keyA, a], [keyB, b]) => {
      const [sa, ca, ta] = order(a.table);
      const [sb, cb, tb] = order(b.table);

      return sa - sb || ca - cb || ta - tb || keyA.localeCompare(keyB);
    })
    .map(([key, group]) => {
      const hint = group.rejected || group.stepError || group.inactive ? undefined : hintOf.get(group.tableKey);

      return {
        key,
        sheetName: group.table === undefined ? '' : sheetNameOf(group.table),
        tableName: group.table === undefined ? group.code : localized(group.table.tableNameL10n) || group.code,
        tableInstanceId: group.table?.tableInstanceId ?? null,
        methodologyCode: group.methodology,
        hint: hint === undefined ? null : hintTextOf(hint),
        rows: [...group.rows.values()]
          .map((row) => (hint === undefined ? { ...row, currentValues: null } : row))
          .sort((a, b) => a.rowNumber - b.rowNumber),
        rejected: group.rejected,
        missingInputs: group.missingInputs,
        stepError: group.stepError,
        traceOff: [...group.traceOff.values()].sort((a, b) => a.methodologyId - b.methodologyId),
        inactive: group.inactive,
        inactiveCount: group.inactiveCount,
      };
    });
}

/** Скільки рядків у групі: поштучні рядки, а для підсумку неактивних (B66) — його кількість. */
export function groupRowCount(group: UnmatchedTableGroup): number {
  return group.inactive ? group.inactiveCount : group.rows.length;
}

/** Загальна кількість рядків у групах. */
export function unmatchedRowCount(groups: readonly UnmatchedTableGroup[]): number {
  return groups.reduce((sum, group) => sum + groupRowCount(group), 0);
}

function hintTextOf(hint: CalculationIssueTableHint): UnmatchedTableHint {
  const columns = hint.columns.map((column) => localized(column.nameL10n) || column.code);
  const single = columns.length === 1;
  const options = hint.options
    .map((option) =>
      single
        ? (option[0] ?? '')
        : option
            // ✎ fg6 F13 P3: назви колонок — один раз у «Calculated only for «A, B»», варіант — значення через « / »;
            // колонка, яку правило не обмежує, — «any».
            .map((value) => (value === '' ? t('document.unmatchedRows.anyValue') : value))
            .join(' / '),
    )
    .filter((text) => text.length > 0);

  const methodologies = hint.methodologies.map((m) => localized(m.nameL10n ?? null) || m.code);

  return { columns, options: [...new Set(options)], methodologies, unrecognizedCondition: hint.unrecognizedCondition ?? null };
}

function groupKey(tableCode: string, sheetCopyId: number | null): string {
  return sheetCopyId === null ? tableCode : `${tableCode}#${String(sheetCopyId)}`;
}

function sheetNameOf(table: DocumentTableDto): string {
  const copy = copyFieldsOf(table);
  const own = copy.sheetCopyId === null ? '' : localized(copy.displayNameL10n ?? null);

  return own.length > 0 ? own : localized(table.sheetNameL10n) || table.sheetCode;
}
