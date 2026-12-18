import { describe, expect, it, vi } from 'vitest';
import { BlobService } from '../src/services/StorageService';

describe('BlobService.putBlob path validation', () => {
    it.each([
        '',
        '../other/file.md',
        'folder/../other/file.md',
        'folder\\..\\other\\file.md',
        '/folder/file.md',
        'folder/file.md/',
        'folder//file.md',
        'folder/./file.md',
        'folder/bad\0name.md',
    ])('rejects invalid blob path %j before calling storage client', async (blobPath) => {
        const getBlockBlobClient = vi.fn();
        const service = Object.create(BlobService.prototype) as BlobService;
        (service as any).blobContainerClient = { getBlockBlobClient };

        await expect(service.putBlob(blobPath, 'content')).rejects.toThrow('Invalid blob path');
        expect(getBlockBlobClient).not.toHaveBeenCalled();
    });
});
