/**
 * ✎ hse400-direct-ref P1 (AC-5, людина 30.11: «через селект в редакторі»): вибір аргументів `DOCVALUE('HSE400', таблиця, рядок)`
 * у наявних автодоповненнях — формул шаблону (`completion.ts`) і скриптів методологій (`scriptCompletion.ts`).
 *
 * ⛔ Чиста функція без Monaco (як `completion.ts`): перевіряється без редактора. Перелік — із сервера
 * (`ExpressionMetadataDto.sources`: шаблони з одним документом на проєкт → таблиці поточної версії → рядки), тож редактор
 * пропонує рівно те, що прийме перевірка (`expr.sourceTemplateUnknown` / `sourceTableUnknown` / `sourceRowUnknown`).
 */

/** Шаблон-джерело з таблицями поточної версії. */
export interface SourceTemplateOption {
  readonly code: string;
  readonly tables: readonly { readonly code: string; readonly rows: readonly string[] }[];
}

/** Аргумент `DOCVALUE`, усередині рядкового літерала якого стоїть курсор. */
export interface SourceArgument {
  /** 0 — шаблон, 1 — таблиця, 2 — рядок. */
  readonly index: 0 | 1 | 2;
  /** Уже набрана частина коду. */
  readonly typed: string;
  /** Шаблон (перший літерал), коли курсор далі за ним. */
  readonly template?: string | undefined;
  /** Таблиця (другий літерал), коли курсор у третьому аргументі. */
  readonly table?: string | undefined;
}

/** Ім'я функції — те саме, що `SourceDocumentForms.Name` сервера. */
export const SourceValueFunction = 'DOCVALUE';

/**
 * Аргумент `DOCVALUE(…)` під курсором; `null` — курсор не в рядковому літералі аргументу або попередній аргумент не
 * літерал (обчислену таблицю редактор не знає — рядків не пропонує).
 *
 * @param before Текст зліва від курсора.
 */
export function sourceArgumentAt(before: string): SourceArgument | null {
  const call = /DOCVALUE\s*\(/gi;
  let start = -1;
  for (let m = call.exec(before); m !== null; m = call.exec(before)) start = m.index + m[0].length;
  if (start < 0) return null;

  const rest = before.slice(start);
  const literals: string[] = [];
  let i = 0;

  for (;;) {
    while (i < rest.length && /\s/.test(rest[i] ?? '')) i++;
    const quote = rest[i];
    if (quote !== "'" && quote !== '"') return null;

    const close = rest.indexOf(quote, i + 1);
    if (close < 0) {
      const index = literals.length;
      if (index > 2) return null;
      return {
        index: index as 0 | 1 | 2,
        typed: rest.slice(i + 1),
        template: literals[0],
        table: literals[1],
      };
    }

    literals.push(rest.slice(i + 1, close));
    i = close + 1;
    while (i < rest.length && /\s/.test(rest[i] ?? '')) i++;
    if (rest[i] !== ',') return null;
    i++;
  }
}

/** Коди для аргументу: шаблони, таблиці обраного шаблону або рядки обраної таблиці, що починаються з набраного. */
export function sourceArgumentOptions(
  argument: SourceArgument,
  sources: readonly SourceTemplateOption[] | undefined,
): readonly string[] {
  const all = sources ?? [];
  const same = (a: string | undefined, b: string): boolean => a !== undefined && a.toUpperCase() === b.toUpperCase();

  let codes: readonly string[];
  if (argument.index === 0) {
    codes = all.map((t) => t.code);
  } else {
    const template = all.find((t) => same(argument.template, t.code));
    if (template === undefined) return [];
    if (argument.index === 1) {
      codes = template.tables.map((t) => t.code);
    } else {
      codes = template.tables.find((t) => same(argument.table, t.code))?.rows ?? [];
    }
  }

  const prefix = argument.typed.toUpperCase();
  return codes.filter((code) => code.toUpperCase().startsWith(prefix));
}
