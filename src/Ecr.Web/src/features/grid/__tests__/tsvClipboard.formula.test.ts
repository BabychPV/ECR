import { describe, expect, it } from 'vitest';
import { parseClipboard } from '../tsvClipboard';
import { toClipboard } from '../tsvCopy';

describe('tsvClipboard: нейтралізація формул Excel (C-1)', () => {
  it('поля-формули дістають апостроф, звичайні числа й текст — ні', () => {
    expect(toClipboard([['=1+1', '-5', '-0.25', '@x', '+A1', 'text']])).toBe("'=1+1\t-5\t-0.25\t'@x\t'+A1\ttext\n");
  });

  it('тригер після пробілу чи лапки теж нейтралізується', () => {
    expect(toClipboard([[' =1', '"=1']])).toBe("' =1\t\"'\"\"=1\"\n");
  });

  it('вставка в ECR повертає оригінали', () => {
    const original = [['=1+1', '-5', '@x', '+A1', 'text', "'=x", "' =x", '\t=a', '-a']];
    expect(parseClipboard(toClipboard(original))).toEqual(original);
  });

  it('апостроф без тригера після нього лишається', () => {
    expect(parseClipboard("'abc\t'5\n")).toEqual([["'abc", "'5"]]);
  });
});
