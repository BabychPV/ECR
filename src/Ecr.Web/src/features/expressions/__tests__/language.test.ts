import { describe, expect, it } from 'vitest';
import { buildLanguageConfiguration, buildMonarchLanguage, type TokenRule } from '../language';

/**
 * Expression language highlighting (`FR-9.15a`).
 *
 * ⚠ The RULES themselves are tested, not Monaco's operation. The reason is technical and
 * stated: `monaco.editor.tokenize` in jsdom fails in the theme service before the first
 * token (`iconsStyleSheet` accesses CSS that does not exist in jsdom). So
 * highlighting in motion is checked in a real browser, and here are the regular
 * expressions and their order, i.e. exactly what a human edits.
 */

/** Rules of the `root` state for a dialect. */
function rootRules(dialect: 'Template' | 'Methodology', functions: string[] = []): TokenRule[] {
  return [...buildMonarchLanguage({ dialect, functionNames: functions }).tokenizer['root']!];
}

/** A rule anchored to the start of the text. */
function anchored(rule: TokenRule): RegExp {
  return new RegExp(`^(?:${rule[0].source})`, rule[0].flags.replace('g', ''));
}

/** The first rule whose pattern matches at the start of the text. */
function firstMatch(rules: readonly TokenRule[], text: string): TokenRule | undefined {
  return rules.find((rule) => anchored(rule).test(text));
}

/**
 * How much text the first matching rule consumes.
 *
 * ⛔ Precisely the length, not the fact of a match: the rule `@[A-Za-z_]\w*` matches
 * `@GCV.Temperature` too - it just takes `@GCV` from it. A test that asks
 * only "which rule fired" would not see such a difference, while on screen it
 * means a different meaning of the expression.
 */
function consumed(rules: readonly TokenRule[], text: string): string | undefined {
  const rule = firstMatch(rules, text);

  return rule === undefined ? undefined : (anchored(rule).exec(text)?.[0] ?? undefined);
}

describe('посилання на формулу «!» — єдина справжня неоднозначність граматики', () => {
    // ⛔ The rule repeats `Parser.State.IsFormulaRef` on the server verbatim:
    // `!X` is a formula reference ONLY in the methodology dialect and ONLY when there is no
    // parenthesis after the name. Diverging from it would mean coloring a negation as a
    // reference exactly in expressions where the difference changes the result.

  it('у методологіях «!BaseEmission» — посилання', () => {
    expect(firstMatch(rootRules('Methodology'), '!BaseEmission')?.[1]).toBe('tag');
  });

  it('у методологіях «!SUM(x)» — заперечення виклику, а не формула на ім’я SUM', () => {
    expect(firstMatch(rootRules('Methodology'), '!SUM(x)')?.[1]).toBe('operator');
  });

  it('у шаблонах «!X» — завжди заперечення: посилань на формули там немає', () => {
    expect(firstMatch(rootRules('Template'), '!BaseEmission')?.[1]).toBe('operator');
  });

  it('«!=» лишається нерівністю в обох діалектах', () => {
        // ⚠ The order of rules here is load-bearing: if the reference were checked earlier,
        // `a != b` would be read as "a" and a reference "= b", and the inequality would vanish
        // from the language.
    for (const dialect of ['Template', 'Methodology'] as const) {
      expect(firstMatch(rootRules(dialect), '!= 1')?.[1]).toBe('operator');
    }
  });
});

describe('дотове ім’я аргументу — ОДНЕ посилання (I.6)', () => {
    // ⛔ The rule repeats `Lexer.ReadDottedName` on the server verbatim. Diverging
    // from it here means exactly what this file forbids itself in the header:
    // the editor shows a different meaning than the parser sees. In the methodology corpus
    // there are 2534 such names - so a divergence would be visible in every second
    // expression.

  it('ФВ-9.15a: «@GCV.HSE400_FG_Makat_Methane» фарбується цілком', () => {
    const rules = rootRules('Methodology');

    expect(consumed(rules, '@GCV.HSE400_FG_Makat_Methane')).toBe(
      '@GCV.HSE400_FG_Makat_Methane',
    );
    expect(firstMatch(rules, '@GCV.HSE400_FG_Makat_Methane')?.[1]).toBe('variable');
  });

  it('кілька крапок поспіль теж одне ім’я', () => {
    expect(consumed(rootRules('Methodology'), '@A.B.C')).toBe('@A.B.C');
  });

  it('ім’я без крапки не змінилося', () => {
    expect(consumed(rootRules('Methodology'), '@Land_Measure_Component_337')).toBe(
      '@Land_Measure_Component_337',
    );
  });

  it('крапка перед цифрою іменем не є — лексер зупиняється там само', () => {
        // ⚠ `@X.5` is the argument `@X`, a dot and a number. Consuming `.5` here would mean
        // coloring as a name something the server will read differently.
    expect(consumed(rootRules('Methodology'), '@X.5')).toBe('@X');
  });

  it('крапка в кінці не втягується', () => {
    expect(consumed(rootRules('Methodology'), '@X.')).toBe('@X');
  });

  it('у шаблонах правило те саме: діалект тут ні до чого', () => {
        // Dotted names do not occur in dialect A, but the rule is shared, and different
        // behavior would mean a second point of definition.
    expect(consumed(rootRules('Template'), '@GCV.Temperature')).toBe('@GCV.Temperature');
  });
});

describe('склад мови приходить іззовні', () => {
  it('відомі функції виділяються', () => {
    const rules = rootRules('Template', ['SUM']);
    const rule = firstMatch(rules, 'SUM(');

    expect(rule?.[1]).toMatchObject({ cases: { '@functions': 'predefined' } });
  });

  it('імена нормалізуються до верхнього регістру', () => {
        // ⚠ The server lexer compares names with `OrdinalIgnoreCase`, so `sum` and `SUM` are
        // the same word. A list in different cases would not match `cases`.
    expect(buildMonarchLanguage({ dialect: 'Template', functionNames: ['sum'] }).functions).toEqual(
      ['SUM'],
    );
  });

  it('невідоме ім’я лишається звичайним ідентифікатором, а не помилкою', () => {
        // ⛔ The absence of highlighting is the signal "I do not know such a function". Red
        // here would mean the editor ITSELF judges correctness - while
        // it has just received the language composition from the network and might not have received it at all.
        // The server reports an error, and it also says which one.
    const rules = rootRules('Template', ['SUM']);
    const rule = firstMatch(rules, 'VLOOKUP(');

    expect(rule?.[1]).toMatchObject({ cases: { '@default': 'identifier' } });
  });
});

describe('чого в мові немає', () => {
  it('правила коментаря не існує в жодному стані', () => {
        // ⛔ There are no comments in the language (`02b` §1). A rule for them would mean that
        // "--" stops being two minuses.
    const language = buildMonarchLanguage({ dialect: 'Methodology', functionNames: [] });
    const rules = Object.values(language.tokenizer).flat();

    expect(rules.filter((rule) => String(rule[1]).includes('comment'))).toEqual([]);
  });

  it('перемикання на коментар не оголошене в налаштуваннях мови', () => {
        // ⚠ Without this Ctrl+/ would insert syntax the language does not accept - and the expression
        // would become unpublishable with a single keystroke.
    expect(buildLanguageConfiguration()).not.toHaveProperty('comments');
  });
});

describe('рядковий літерал', () => {
  it('екранування — подвоєння лапки, а не зворотна коса', () => {
        // ⛔ `02b` §1. The doubling rule must come FIRST in the string state:
        // otherwise `''` closes the literal instead of giving one quote inside.
    const state = buildMonarchLanguage({
      dialect: 'Template',
      functionNames: [],
    }).tokenizer['string']!;

    expect(state[0]?.[0].source).toBe("''");
    expect(state[0]?.[1]).toBe('string.escape');
  });
});

describe('усередині квадратних дужок', () => {
  it('ключ рядка — це ім’я, а не число', () => {
        // ⛔ `[7001001]` is a row name. Coloring it as a quantity would mean
        // hinting that it can be used in calculations.
    const state = buildMonarchLanguage({
      dialect: 'Template',
      functionNames: [],
    }).tokenizer['reference']!;

    expect(firstMatch(state, '7001001]')?.[1]).toBe('type.identifier');
  });

  it('предикат ЗАМІНЮЄ стан посилання, а не вкладається в нього', () => {
        // ⛔ With `next` instead of `switchTo` the closing parenthesis of a predicate would return the
        // tokenizer to the reference state instead of the expression, and the rest of the formula
        // would be colored by the rules of square brackets.
    const state = buildMonarchLanguage({
      dialect: 'Template',
      functionNames: [],
    }).tokenizer['reference']!;

    expect(firstMatch(state, 'WHERE [Category] = 1]')?.[1]).toMatchObject({
      switchTo: '@predicate',
    });
  });
});
