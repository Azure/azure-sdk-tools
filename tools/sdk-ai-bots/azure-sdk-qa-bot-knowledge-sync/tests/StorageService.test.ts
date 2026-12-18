import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const mockUpload = vi.fn().mockResolvedValue({});

vi.mock('@azure/storage-blob', () => ({
    BlobServiceClient: class {
        getContainerClient() {
            return {
                getBlockBlobClient: () => ({ upload: mockUpload }),
            };
        }
    },
}));

vi.mock('@azure/identity', () => ({
    ChainedTokenCredential: class {},
    ManagedIdentityCredential: class {},
    AzureCliCredential: class {},
}));

import { BlobService } from '../src/services/StorageService';

describe('BlobService.putBlob', () => {
    const originalEnv = { ...process.env };

    beforeEach(() => {
        vi.clearAllMocks();
        process.env.STORAGE_ACCOUNT_NAME = 'testaccount';
        process.env.STORAGE_KNOWLEDGE_CONTAINER = 'testcontainer';
    });

    afterEach(() => {
        process.env = { ...originalEnv };
    });

    it.each([
        '../typespec_docs/qa-proof.md',
        'alloy_framework_docs/../typespec_docs/qa-proof.md',
        '/typespec_docs/qa-proof.md',
        'typespec_docs\\qa-proof.md',
        'C:qa-proof.md',
        'typespec_docs//qa-proof.md',
    ])('rejects unsafe blob path %j before calling Azure Storage', async (blobPath) => {
        const service = new BlobService();
        await expect(service.putBlob(blobPath, 'content')).rejects.toThrow(/Invalid blob path/);
        expect(mockUpload).not.toHaveBeenCalled();
    });

    it('uploads valid namespaced blob paths', async () => {
        const service = new BlobService();
        await service.putBlob('alloy_framework_docs/guides/subpage.md', 'content');
        expect(mockUpload).toHaveBeenCalledTimes(1);
    });
});
