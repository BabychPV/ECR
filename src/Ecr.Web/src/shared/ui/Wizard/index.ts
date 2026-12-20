/**
 * Entry point of the `Wizard` set (directive No. 15 §2, layer 3).
 *
 * ⚠ A folder, not a single file: the wizard will grow general-purpose steps
 * (file choice for import, period choice), and each such step is a new file
 * NEXT TO it, not another hundred lines in `Wizard.tsx` (CLAUDE.md §2: "new
 * functionality goes in new files, not in existing large ones").
 */
export {
  Wizard,
  WizardReviewStepId,
  type WizardApi,
  type WizardExit,
  type WizardLabels,
  type WizardProps,
  type WizardStep,
  type WizardStepError,
  type WizardStepRenderArgs,
  type WizardStepValidation,
} from './Wizard';
