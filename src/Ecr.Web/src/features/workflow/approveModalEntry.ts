/**
 * A step between `lazyDialogs` and the approval dialog: the bundler writes the list of a lazy chunk's files next to its `import()`,
 * and the list of this dialog is long (the rows of the journal). Here it is loaded with the dialog; in `lazyDialogs` it would be paid
 * for by the grid chunk, which is at its size limit.
 */
export const loadApproveModal = async () => (await import('./ApproveModal')).ApproveModal;
