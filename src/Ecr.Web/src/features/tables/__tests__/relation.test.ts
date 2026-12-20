import { describe, it, expect } from 'vitest';
import type { TableRelationDto, TemplateStructureDto } from '@/api/types';
import {
  draftOf,
  emptyDraft,
  relationBody,
  tableOptions,
  whyCannotSave,
} from '@/features/tables/relation';

/**
 * Rules of the table relation draft (`ФВ-2.12`).
 *
 * ⚠ A module with no React and no network: what the form WILL SEND is checked, and
 * what it will not send. Rendering the same logic would cost seconds and
 * prove the same.
 */
describe('Чернетка зв’язку між таблицями', () => {
  it('порожня чернетка не зберігається без коду', () => {
    expect(whyCannotSave(emptyDraft())).toBe('CodeEmpty');
  });

  /**
   * ⛔ Mutation proof, the same as `table.test.ts` (Q-336): an empty
   * code and an invalid code must DIFFER, not collapse into one blocker
   * value — otherwise the message on screen does not change when the field
   * is already filled but contains characters outside `[A-Za-z][A-Za-z0-9_]*`.
   */
  it('порожній код і недопустимий код — РІЗНІ причини', () => {
    const empty = whyCannotSave({ ...emptyDraft(), code: '' });
    const invalid = whyCannotSave({ ...emptyDraft(), code: 'ab-[cd]' });

    expect(empty).toBe('CodeEmpty');
    expect(invalid).toBe('CodeInvalid');
    expect(empty).not.toBe(invalid);
  });

  it('код лише з пробілів — теж «порожній», а не «недопустимий»', () => {
    expect(whyCannotSave({ ...emptyDraft(), code: '   ' })).toBe('CodeEmpty');
  });

  it('код, що починається з цифри — недопустимий', () => {
    expect(whyCannotSave({ ...emptyDraft(), code: '1abc' })).toBe('CodeInvalid');
  });

  it('таблиця не може бути пов’язана сама із собою', () => {
    const draft = {
      ...emptyDraft(),
      code: 'SelfLink',
      sourceTableDefId: 5,
      targetTableDefId: 5,
      matchJson: '{"by":"RowKey"}',
    };

    // ⛔ The same as `CK_Rel_NotSelf` in the schema: without this answer the user
    // would get not a form refusal but a database error.
    expect(whyCannotSave(draft)).toBe('Self');
  });

  it('зв’язок без зіставлення рядків не зберігається', () => {
    const draft = {
      ...emptyDraft(),
      code: 'Rollup7',
      sourceTableDefId: 5,
      targetTableDefId: 6,
      matchJson: '   ',
    };

    // ⚠ The quietest of possible emptinesses: a relation looks configured and
    // joins no row.
    expect(whyCannotSave(draft)).toBe('Match');
  });

  /**
   * ⛔ UI audit, lane 7 (`Q-337`): the form accepted absolutely any text in
   * "Row matching" — `totally not valid syntax {{{ ??? nonsense_column_xyz`
   * was saved successfully (`200 OK`), and a subsequent `GET` confirmed that it
   * stayed saved literally.
   */
  it.each(['totally not valid syntax {{{ ??? nonsense_column_xyz', '{not even close to json', '[1, 2, 3'])(
    'синтаксично некоректний matchJson блокує збереження: %s',
    (matchJson) => {
      const draft = {
        ...emptyDraft(),
        code: 'Rollup7',
        sourceTableDefId: 5,
        targetTableDefId: 6,
        matchJson,
      };

      expect(whyCannotSave(draft)).toBe('MatchSyntax');
    },
  );

  /**
   * ⛔ `"true"` — valid JSON, but not an object. For a `Rollup` relation this is
   * a semantically useless predicate (a cross join of every source row with every
   * target row) with no hint that this is probably not what was
   * meant. The model of a structured predicate in the app
   * (`MethodologyRule`, `CalculationBinding`) is always a JSON object.
   */
  it.each(['true', '42', '"just a string"', '[1, 2, 3]'])(
    'валідний JSON, що не є об\'єктом, теж блокує збереження: %s',
    (matchJson) => {
      const draft = {
        ...emptyDraft(),
        code: 'Rollup7',
        sourceTableDefId: 5,
        targetTableDefId: 6,
        matchJson,
      };

      expect(whyCannotSave(draft)).toBe('MatchSyntax');
    },
  );

  it('повна чернетка зберігається', () => {
    const draft = {
      ...emptyDraft(),
      code: 'Rollup7',
      sourceTableDefId: 5,
      targetTableDefId: 6,
      matchJson: '{"by":"RowKey"}',
    };

    expect(whyCannotSave(draft)).toBeNull();
  });

  it('порожній mapJson їде як null, а не як порожній рядок', () => {
    const body = relationBody({
      ...emptyDraft(),
      code: 'Rollup7',
      sourceTableDefId: 5,
      targetTableDefId: 6,
      matchJson: ' {"by":"RowKey"} ',
      mapJson: '   ',
    });

    // «No transfer» and «transfer described by an empty string» are different
    // states, and the second makes no sense.
    expect(body.mapJson).toBeNull();
    expect(body.matchJson).toBe('{"by":"RowKey"}');
  });

  it('чернетка з наявного зв’язку не дозволяє перейменувати код', () => {
    const relation: TableRelationDto = {
      id: 1,
      code: 'Rollup7',
      relationKind: 'Rollup',
      sourceTableDefId: 5,
      sourceTableCode: 'Main',
      targetTableDefId: 6,
      targetTableCode: 'Consolidation',
      matchJson: '{"by":"RowKey"}',
      mapJson: null,
      onSourceChange: 0,
      isActive: true,
    };

    expect(draftOf(relation).isNew).toBe(false);
    expect(draftOf(relation).mapJson).toBe('');
  });

  it('таблиці для вибору беруться зі структури і несуть код аркуша', () => {
    const structure = {
      templateVersionId: 7,
      presentationRevision: 0,
      sheets: [
        {
          id: 1,
          code: 'Water',
          nameL10n: { values: {} },
          ordinal: 1,
          tables: [
            {
              id: 5,
              code: 'Main',
              layoutKind: 'Matrix',
              rowMode: 'Fixed',
              maxDynamicRows: null,
              columns: [],
              rows: [],
            },
          ],
        },
      ],
    } as unknown as TemplateStructureDto;

    // ⚠ Table codes are unique only within a sheet: two `Main`s in the list without
    // the sheet code cannot be told apart.
    expect(tableOptions(structure)).toEqual([{ id: 5, label: 'Water · Main' }]);
  });
});
