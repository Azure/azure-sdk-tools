import * as fs from 'node:fs';
import * as os from 'node:os';
import * as path from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const { execFileSync, getGitHubEnvironment } = vi.hoisted(() => ({
    execFileSync: vi.fn(),
    getGitHubEnvironment: vi.fn()
}));

vi.mock('child_process', () => ({ execFileSync }));
vi.mock('../src/services/GitHubAuthentication', () => ({ getGitHubEnvironment }));

import { setupDocumentationRepositories } from '../src/DailySyncKnowledge';
import { ConfigurationLoader, RepositoryConfig } from '../src/services/ConfigurationLoader';

describe('setupDocumentationRepositories', () => {
    let tempDir: string;
    let docsDir: string;

    beforeEach(() => {
        vi.clearAllMocks();
        tempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-git-'));
        docsDir = path.join(tempDir, 'docs');
        fs.mkdirSync(docsDir, { recursive: true });

        vi.spyOn(console, 'log').mockImplementation(() => {});
        vi.spyOn(console, 'warn').mockImplementation(() => {});
        vi.spyOn(console, 'error').mockImplementation(() => {});

        execFileSync.mockImplementation((command: string, args: string[], options?: { cwd?: string }) => {
            if (command === 'git' && args[0] === 'clone' && options?.cwd) {
                const targetDir = path.resolve(options.cwd, args[args.length - 1]);
                fs.mkdirSync(path.join(targetDir, '.git', 'info'), { recursive: true });
            }
            return Buffer.alloc(0);
        });
    });

    afterEach(() => {
        vi.restoreAllMocks();
        fs.rmSync(tempDir, { recursive: true, force: true });
    });

    it('uses execFileSync with argument arrays, explicit cwd, and shell: false for sparse and full clones', async () => {
        const originalCwd = process.cwd();
        const repos: RepositoryConfig[] = [
            {
                name: 'typespec',
                url: 'https://github.com/microsoft/typespec.git',
                path: 'typespec',
                branch: 'main',
                sparseCheckout: ['/website/src/content/docs/docs', '/packages/http-specs/specs'],
                authType: 'public'
            },
            {
                name: 'azure-sdk-for-java.wiki',
                url: 'https://github.com/Azure/azure-sdk-for-java.wiki.git',
                path: 'azure-sdk-for-java.wiki',
                branch: 'master',
                authType: 'public'
            }
        ];
        vi.spyOn(ConfigurationLoader, 'getRepositoryConfigs').mockReturnValue(repos);

        await setupDocumentationRepositories(docsDir);

        const resolvedDocsDir = path.resolve(docsDir);
        const sparseRepoPath = path.resolve(resolvedDocsDir, 'typespec');

        expect(execFileSync).toHaveBeenCalledTimes(5);
        expect(execFileSync).toHaveBeenNthCalledWith(
            1,
            'git',
            ['config', '--global', 'http.version', 'HTTP/1.1'],
            { stdio: 'pipe', shell: false }
        );
        expect(execFileSync).toHaveBeenNthCalledWith(
            2,
            'git',
            ['clone', '--filter=blob:none', '--sparse', '--', 'https://github.com/microsoft/typespec.git', 'typespec'],
            { cwd: resolvedDocsDir, stdio: 'pipe', env: process.env, shell: false }
        );
        expect(execFileSync).toHaveBeenNthCalledWith(
            3,
            'git',
            ['config', 'core.sparseCheckout', 'true'],
            { cwd: sparseRepoPath, stdio: 'pipe', env: process.env, shell: false }
        );
        expect(execFileSync).toHaveBeenNthCalledWith(
            4,
            'git',
            ['checkout', 'main'],
            { cwd: sparseRepoPath, stdio: 'pipe', env: process.env, shell: false }
        );
        expect(execFileSync).toHaveBeenNthCalledWith(
            5,
            'git',
            ['clone', '--', 'https://github.com/Azure/azure-sdk-for-java.wiki.git', 'azure-sdk-for-java.wiki'],
            { cwd: resolvedDocsDir, stdio: 'pipe', env: process.env, shell: false }
        );

        const sparseFile = fs.readFileSync(path.join(sparseRepoPath, '.git', 'info', 'sparse-checkout'), 'utf8');
        expect(sparseFile).toBe('/website/src/content/docs/docs\n/packages/http-specs/specs');
        expect(process.cwd()).toBe(originalCwd);
    });

    it('passes shell metacharacters literally as discrete git arguments with shell: false', async () => {
        const markerFile = path.join(tempDir, 'should-not-exist');
        const repos: RepositoryConfig[] = [
            {
                name: 'metachar-repo',
                url: `https://github.com/org/repo.git; touch ${markerFile}`,
                path: 'repo && echo pwned',
                branch: 'main$(whoami)`id`',
                sparseCheckout: ['/docs'],
                authType: 'public'
            }
        ];
        vi.spyOn(ConfigurationLoader, 'getRepositoryConfigs').mockReturnValue(repos);

        await setupDocumentationRepositories(docsDir);

        const resolvedDocsDir = path.resolve(docsDir);
        const repoPath = path.resolve(resolvedDocsDir, 'repo && echo pwned');

        expect(execFileSync).toHaveBeenCalledWith(
            'git',
            ['clone', '--filter=blob:none', '--sparse', '--', repos[0].url, repos[0].path],
            { cwd: resolvedDocsDir, stdio: 'pipe', env: process.env, shell: false }
        );
        expect(execFileSync).toHaveBeenCalledWith(
            'git',
            ['checkout', repos[0].branch],
            { cwd: repoPath, stdio: 'pipe', env: process.env, shell: false }
        );
        expect(fs.existsSync(markerFile)).toBe(false);
    });

    it.each(['-f', '--upload-pack=evil', ''])('rejects unsafe branch name %j before calling git checkout', async (branch) => {
        const repos: RepositoryConfig[] = [
            {
                name: 'bad-branch-repo',
                url: 'https://github.com/org/repo.git',
                path: 'bad-branch-repo',
                branch,
                sparseCheckout: ['/docs'],
                authType: 'public'
            }
        ];
        vi.spyOn(ConfigurationLoader, 'getRepositoryConfigs').mockReturnValue(repos);

        await expect(setupDocumentationRepositories(docsDir)).rejects.toThrow('Repository setup failed: bad-branch-repo');
        expect(execFileSync).not.toHaveBeenCalledWith('git', expect.arrayContaining(['checkout']), expect.anything());
    });

    it.each(['../escape', '.', path.resolve(os.tmpdir(), 'abs-escape')])('rejects unsafe repository path %j before cloning', async (repoPath) => {
        const repos: RepositoryConfig[] = [
            {
                name: 'bad-path-repo',
                url: 'https://github.com/org/repo.git',
                path: repoPath,
                branch: 'main',
                authType: 'public'
            }
        ];
        vi.spyOn(ConfigurationLoader, 'getRepositoryConfigs').mockReturnValue(repos);

        await expect(setupDocumentationRepositories(docsDir)).rejects.toThrow('Repository setup failed: bad-path-repo');
        expect(execFileSync).not.toHaveBeenCalledWith('git', expect.arrayContaining(['clone']), expect.anything());
    });

    it('passes token-authenticated environment without leaking credentials on git failure', async () => {
        const tokenEnv = {
            ...process.env,
            GIT_CONFIG_COUNT: '1',
            GIT_CONFIG_KEY_0: 'http.https://github.com/Azure/typespec-cpp.git.extraheader',
            GIT_CONFIG_VALUE_0: 'Authorization: Basic c2VjcmV0'
        };
        getGitHubEnvironment.mockResolvedValue(tokenEnv);
        vi.spyOn(ConfigurationLoader, 'getRepositoryConfigs').mockReturnValue([
            {
                name: 'typespec-cpp',
                url: 'https://github.com/Azure/typespec-cpp.git',
                path: 'typespec-cpp',
                branch: 'main',
                sparseCheckout: ['/docs'],
                authType: 'token',
                token: 'secret-token'
            }
        ]);

        execFileSync.mockImplementation((command: string, args: string[]) => {
            if (command === 'git' && args[0] === 'clone') {
                throw new Error('fatal: Authorization: Basic c2VjcmV0');
            }
            return Buffer.alloc(0);
        });

        await expect(setupDocumentationRepositories(docsDir)).rejects.toThrow('Repository setup failed: typespec-cpp');
        expect(getGitHubEnvironment).toHaveBeenCalledWith('https://github.com/Azure/typespec-cpp.git', 'secret-token');
        expect(execFileSync).toHaveBeenCalledWith(
            'git',
            ['clone', '--filter=blob:none', '--sparse', '--', 'https://github.com/Azure/typespec-cpp.git', 'typespec-cpp'],
            { cwd: path.resolve(docsDir), stdio: 'pipe', env: tokenEnv, shell: false }
        );
    });
});
