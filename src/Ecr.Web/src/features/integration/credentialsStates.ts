/** Keys of refusals after which the only action is to enter the password again ("not read" / "rejected" states). */
export const CredentialsStateKeys: Readonly<Record<string, string>> = {
  'err.ECR-INT-0502.credentialsRejected': 'sources.credentialsRejected',
  'err.ECR-INT-0502.credentialsUnreadable': 'sources.credentialsUnreadable',
  'integration.test.failed.credentialsRejected': 'sources.credentialsRejected',
  'integration.test.failed.credentialsUnreadable': 'sources.credentialsUnreadable',
};
