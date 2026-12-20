import { useCallback, useState } from 'react';

/**
 * The value of an input field that belongs to the field ITSELF while the user is typing in it.
 *
 * ⛔ Rule (live stand, 2026-09-24, `drop-repro.mjs`): what is typed into a field is
 * the source of truth for the field while it has focus. The page address, the deferred
 * filter, auto-selection are DERIVED from the field and never write into it while
 * the user is typing.
 *
 * Why this is not a minor point. A field CONTROLLED by a value from the address (`value={urlValue}`)
 * loses characters: react-router applies navigation as a transition (`startTransition`),
 * so the address updates LATER than the input event. Meanwhile React returns the old `value`
 * to the controlled field — and the next keystroke lands on top of the old
 * value. Typing `R12345` into "Row key" with the CPU slowed 4× produced
 * `"R"` or `"5"` in the field (5 of 5 attempts); "Rule" — `"C3"`, `"S3"`. The period
 * auto-selection that appended `202609` to a just-cleared field produced `202608202609`.
 *
 * How it works:
 *  - `value` — the field's local state; `setValue` changes only it (writing to the
 *    address/filter is done by the caller itself, alongside);
 *  - the external value (`external`) is accepted into the field only when it has
 *    REALLY changed and the field is NOT focused — i.e. it changed from outside:
 *    navigation, "Back", the reset button (the click moves focus to the button);
 *  - while the field has focus, the external value is ignored entirely: the echo
 *    of its own typing from the address arrives late and carries an OLDER value.
 *
 * ⚠ Blur does NOT pull in the external value: at that moment the address may still carry
 * a late echo (the user typed and immediately pressed Tab), and pulling
 * it in would erase the last characters — exactly the defect fixed
 * here. The next real change from outside will be accepted anyway.
 *
 * ⚠ No sync effect: the external value is compared during render
 * (the "adjusting state when a prop changes" pattern from the React docs), so
 * the field does not paint a frame with the old value.
 */
interface FieldDraft<T> {
  /** What the field shows. */
  readonly value: T;

  /** Change the field value (the field only — not the address). */
  readonly setValue: (value: T) => void;

  /** Whether the field currently has focus. */
  readonly focused: boolean;

  /** Focus handlers — spread onto the input field. */
  readonly onFocus: () => void;
  readonly onBlur: () => void;
}

export function useFieldDraft<T>(external: T): FieldDraft<T> {
  const [value, setValue] = useState<T>(external);
  const [seen, setSeen] = useState<T>(external);
  const [focused, setFocused] = useState(false);

  if (!Object.is(external, seen)) {
    setSeen(external);
    if (!focused) setValue(external);
  }

  const onFocus = useCallback(() => setFocused(true), []);
  const onBlur = useCallback(() => setFocused(false), []);

  return { value, setValue, focused, onFocus, onBlur };
}
