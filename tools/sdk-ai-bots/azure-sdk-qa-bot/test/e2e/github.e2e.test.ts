import { describe, it, expect } from 'vitest';

const requiredEnvironmentVariables = [
  'STORAGE_ACCOUNT_NAME',
  'BLOB_CONTAINER_NAME',
  'CHANNEL_CONFIG_BLOB_NAME',
  'TENANT_CONFIG_BLOB_NAME',
];
const hasRequiredEnvironment = requiredEnvironmentVariables.every((name) => process.env[name]);

// TODO: Add more tests to cover all branches and edge cases
describe.skipIf(!hasRequiredEnvironment)('GitHub E2E', () => {
  it('fetches pull request details', async () => {
    // Delay config-dependent imports so local unit runs can skip without Azure settings.
    const { GithubClient } = await import('../../src/github/GithubClient.js');
    const prUrl = 'https://github.com/Azure/azure-rest-api-specs/pull/34201';
    const details = await new GithubClient().getPullRequestDetails(prUrl, {});

    expect(details?.basic.labels).contains('TypeSpec');
  });
});
