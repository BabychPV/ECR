import type { JSX } from 'react';
import { Button, Code, Group } from '@mantine/core';
import { showApiError, showDone } from './notify';

/**
 * Monospaced code (`KIT.md` §6.7 `CodeText`, step `UI-04` of directive №15).
 *
 * ⚠ The inline variant is `Document.Approve`, `ECR-PRD-4223`, `B12`; the block one
 * is the text of a formula or rule, and it has the copy button: a formula
 * is carried over into the expression editor or into a support request, and selecting it
 * with the mouse in a table is the small annoyance that makes people take a screenshot
 * instead of sending the text.
 */

/**
 * Button and confirmation labels.
 *
 * ⚠ Literals, not `t()` - the same deliberate compromise already accepted
 * for `notificationCloseButtonProps` in `notify.ts` and for
 * `passwordToggleProps` in `pages/LoginPage.tsx`: app strings come from the
 * server catalog (`09-seed.sql`), there is no key for these two labels there, and
 * a bare `t()` without a string would show the user a marked key (`⟦…⟧`)
 * instead of the button label. Adding keys to the seed for a component without a screen is
 * forbidden by `D15-06`; they will arrive with `UI-09` and replace the props below
 * without rework.
 */
const DefaultCopyLabel = 'Copy';
const DefaultCopiedMessage = 'Copied';

interface CodeTextProps {
  /** The code itself. */
  readonly children: string;

  /** As a block (`<pre>`) with a copy button - for formulas and rules. */
  readonly block?: boolean | undefined;

  /** Copy button label; it is also its accessible name. */
  readonly copyLabel?: string | undefined;

  /** Toast text after a successful copy. */
  readonly copiedMessage?: string | undefined;
}

/**
 * Monospaced code; as a block - with copying.
 *
 * ⛔ Empty code is not drawn (`D15-06`): neither an empty `<code>` nor a «Copy»
 * button that puts an empty string on the clipboard. An empty code frame in a drawer
 * reads as «there is code, and it is empty», which is a different claim than «there is
 * no code».
 */
export function CodeText({
  children,
  block = false,
  copyLabel = DefaultCopyLabel,
  copiedMessage = DefaultCopiedMessage,
}: CodeTextProps): JSX.Element | null {
  if (children.trim().length === 0) return null;

  if (!block) {
    return <Code data-code-text="">{children}</Code>;
  }

  /**
   * ⛔ `try`/`catch` is mandatory here, and not «just in case»:
   * `navigator.clipboard` is ABSENT in an insecure context (`http://` not on
   * `localhost`) - i.e. exactly where this app lives in a corporate
   * network. Without catching, a call to `undefined.writeText` throws
   * `TypeError` from the event handler, React 19 raises it to the error boundary, and
   * pressing «Copy» takes down the SCREEN. A clipboard failure is no reason
   * to lose a page with unsaved edits.
   *
   * ⚠ The cause is shown in the words of the server/browser (`showApiError`), not as
   * «failed»: «Document is not focused» and «Write permission denied» are
   * two different user actions, and generalizing would throw away the only hint
   * (`FR-14.24`).
   */
  async function copy(): Promise<void> {
    try {
      await navigator.clipboard.writeText(children);
      showDone(copiedMessage);
    } catch (error) {
      showApiError(error);
    }
  }

  return (
    <Group gap="xs" align="flex-start" wrap="nowrap" data-code-text-block="">
      <Code block data-code-text="">
        {children}
      </Code>

      {/* ⚠ No fixed width (`FV-14.30`): the Kazakh and Russian
          translations of the label are 20-40 % longer than the English one. */}
      <Button
        variant="default"
        data-code-text-copy=""
        onClick={() => {
          void copy();
        }}
      >
        {copyLabel}
      </Button>
    </Group>
  );
}
