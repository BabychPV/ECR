import { useState, type JSX, type ReactNode } from 'react';
import './ComparedValue.css';

/** Longer texts are shown shortened, with an ellipsis, and open in full. */
const LongFrom = 120;

/** Up to this length the value stays on one line: numbers of the storage, dates, codes. */
const ShortUpTo = 36;

interface ComparedValueProps {
  /** The value as text; what an empty one is called is up to the caller. */
  readonly text: string;

  /** The value it stands against: two long texts with the same beginning are shown in full, or they would look equal. */
  readonly against?: string | undefined;
}

/**
 * One of two values a person decides between (yours / theirs, was / becomes).
 *
 * ⛔ The rule: a value is never cut so that it reads as another value ("theirs 1" instead of 11). It wraps; a long text ends
 * with an ellipsis and opens in full by a click or by Enter, and the full text is in the tooltip.
 */
export function ComparedValue({ text, against }: ComparedValueProps): JSX.Element {
  if (text.length > LongFrom && shortened(text) !== shortened(against ?? '')) return <LongValue text={text} />;

  return (
    <span className="ecr-compared-value" data-compared-value="" data-short={text.length <= ShortUpTo ? '' : undefined}>
      {text}
    </span>
  );
}

function LongValue({ text }: { readonly text: string }): JSX.Element {
  const [open, setOpen] = useState(false);

  const toggle = (): void => setOpen((current) => !current);

  // ⛔ Not a <button>: browsers draw it as a box, and the comma after the value fell to a line of its own.
  return (
    <span
      role="button"
      tabIndex={0}
      className="ecr-compared-value ecr-compared-value-long"
      data-compared-value=""
      aria-expanded={open}
      title={open ? undefined : text}
      onClick={toggle}
      onKeyDown={(event) => {
        if (event.key !== 'Enter' && event.key !== ' ') return;
        event.preventDefault();
        toggle();
      }}
    >
      {open ? text : shortened(text)}
    </span>
  );
}

function shortened(text: string): string {
  // By code points: half of a surrogate pair would be drawn as a "broken" character.
  return `${[...text.slice(0, LongFrom)].slice(0, -1).join('').trimEnd()}…`;
}

/**
 * A catalogue sentence with values in it, each as a node: the order of the values is up to the language.
 *
 * @param sentence Builds the sentence from the marks standing for the values.
 */
export function sentenceWithValues(
  sentence: (marks: readonly [string, string]) => string,
  values: readonly [ReactNode, ReactNode],
): ReactNode[] {
  // Private-use characters: no catalogue text and no keyboard contains them.
  // A mark takes the comma or full stop after it along: a line never starts with it.
  return sentence([Marks[0], Marks[1]])
    .split(/([\uE000\uE001][,.;:)]*)/)
    .map((part, index) => {
      const at = Marks.indexOf(part.charAt(0));

      return at < 0 ? part : (
        <span key={index} className="ecr-compared-glue">
          {values[at]}
          {part.slice(1)}
        </span>
      );
    });
}

const Marks: readonly [string, string] = ['\uE000', '\uE001'];
