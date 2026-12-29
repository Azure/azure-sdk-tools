import { describe, it, expect, afterAll, vi } from 'vitest';
import { processMarkdownFile, processSourceDirectory, resolveContainedSourcePath } from '../src/DailySyncKnowledge';
import { ConfigurationLoader } from '../src/services/ConfigurationLoader';
import { BlobService } from '../src/services/StorageService';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';

const tmpDirs: string[] = [];

vi.mock('../src/services/StorageService', () => ({
  BlobService: class {
    hasContentChanged() { return true; }
    hasMetadataChanged() { return false; }
  }
}));

describe('processMarkdownFile', () => {
  it('generates filename from path when frontmatter missing', () => {
  const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-test-'));
  tmpDirs.push(tempDir);
    const filePath = path.join(tempDir, 'nested', 'file.md');
    fs.mkdirSync(path.dirname(filePath), { recursive: true });
    fs.writeFileSync(filePath, 'Body');

    const source = { path: '', folder: 'folder' } as any;
    const processed = processMarkdownFile(filePath, source, tempDir);
    expect(processed.filename).toBe('nested#file.md');
    expect(processed.blobPath).toBe('folder/nested#file.md');
    expect(processed.content).toContain('Body');
  });

  it('lowercases filename when fileNameLowerCase flag set', () => {
  const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-test-'));
  tmpDirs.push(tempDir);
    const filePath = path.join(tempDir, 'Name.md');
    fs.writeFileSync(filePath, '---\ntitle: Title\npermalink: MyFile\n---\n');
    const source = { path: '', folder: 'folder', fileNameLowerCase: true } as any;
    const processed = processMarkdownFile(filePath, source, tempDir);
    expect(processed.blobPath).toBe('folder/myfile');
  });

  it('processes only configured specs paths and preserves repository-relative citations', async () => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-test-'));
    tmpDirs.push(root);
    const included = [
      'documentation/contributing/typespec-development-process.md',
      'documentation/specification-guidelines/azure-service-versioning-guide.md',
      'documentation/validation/sdk-breaking-changes.md',
      'documentation/validation/sdk-validation.md',
      'documentation/ci-fix.md',
      'documentation/sdkautomation/README.md',
      'documentation/openapi-authoring-automated-guidelines.md',
      'documentation/Semantic-and-Model-Violations-Reference.md',
      'documentation/validation/swagger-breaking-change.md',
      'documentation/x-ms-examples.md',
      'eng/tools/typespec-suppressions/README.md',
      '.github/arm-leases/README.md',
      '.github/workflows/src/package-name-approval/PACKAGE-NAME-REVIEW-PROCESS.md'
    ];
    const excluded = [
      'documentation/Getting started with OpenAPI specifications.md',
      'documentation/samplefiles/readme.csharp.md',
      'documentation/samplefiles-dp/samplefiles-dp-for-single-client/README.md',
      'documentation/api-scenario/how-to/QuickStart.md',
      'documentation/restler/QuickStart.md',
      'documentation/backlog-triage.md',
      'documentation/api-reviewer-agent.md',
      '.github/arm-leases/maintenance.md',
      'eng/tools/typespec-suppressions/notes.md',
      'README.md'
    ];
    for (const relativePath of [...included, ...excluded]) {
      const file = path.join(root, relativePath);
      fs.mkdirSync(path.dirname(file), { recursive: true });
      fs.writeFileSync(file, '# Repository guidance\n\nContent.');
    }
    const target = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-test-'));
    tmpDirs.push(target);
    const sources = ConfigurationLoader.getDocumentationSources()
      .filter(source => source.folder === 'azure_rest_api_specs_docs');
    expect(sources).toHaveLength(4);
    const filenames: string[] = [];
    for (const source of sources) {
      const sourceDir = path.join(root, path.relative('docs/azure-rest-api-specs', source.path));
      const result = await processSourceDirectory(
        sourceDir, source, target, new Map(), new BlobService(), root
      );
      const selectedPath = path.relative(root, sourceDir).replace(/\\/g, '/');
      const expected = included.filter(file => file === selectedPath || file.startsWith(`${selectedPath}/`));
      expect(result.changedFiles.map(file => file.filename).sort()).toEqual(
        expected.map(file => file.replace(/\//g, '#')).sort()
      );
      expect(result.totalProcessed).toBe(expected.length);
      filenames.push(...result.changedFiles.map(file => file.filename));
    }
    expect(filenames.sort()).toEqual(included.map(file => file.replace(/\//g, '#')).sort());
    expect(new Set(filenames).size).toBe(included.length);
  });

  it('preserves directory-relative and single-file filenames without a citation root', async () => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-test-'));
    tmpDirs.push(root);
    const docs = path.join(root, 'documentation');
    fs.mkdirSync(docs);
    const file = path.join(docs, 'guide.md');
    fs.writeFileSync(file, '# Guide\n\nContent.');
    const target = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-test-'));
    tmpDirs.push(target);
    const source = { path: docs, folder: 'folder' };
    for (const sourceDir of [docs, file]) {
      const result = await processSourceDirectory(sourceDir, source, target, new Map(), new BlobService());
      expect(result.changedFiles.map(file => file.filename)).toEqual(['guide.md']);
    }
  });

  it('uses the citation root for metadata overrides while restricting the scan', async () => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-test-'));
    tmpDirs.push(root);
    const docs = path.join(root, 'documentation');
    fs.mkdirSync(docs);
    fs.writeFileSync(path.join(docs, 'guide.md'), '# Guide\n\nContent.');
    fs.writeFileSync(path.join(root, 'unselected.md'), '# Other\n\nContent.');
    const target = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-test-'));
    tmpDirs.push(target);
    const result = await processSourceDirectory(
      docs, {
        path: docs,
        folder: 'folder',
        metadata: { scope: 'branded' },
        overrides: [{
          pattern: 'documentation/*.md',
          metadata: { scope: 'branded', service_type: 'management-plane' }
        }]
      },
      target, new Map(), new BlobService(), root
    );
    expect(result.changedFiles).toHaveLength(1);
    expect(result.changedFiles[0].blobPath).toBe('folder/documentation#guide.md');
    expect(result.changedFiles[0].metadata).toEqual({
      scope: 'branded', service_type: 'management-plane'
    });
  });

  it('matches ignored paths with either separator without affecting generated sources', async () => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-test-'));
    tmpDirs.push(root);
    fs.mkdirSync(path.join(root, 'nested'));
    fs.writeFileSync(path.join(root, 'nested', 'guide.md'), '# Excluded\n\nContent.');
    const target = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-test-'));
    tmpDirs.push(target);
    for (const ignoredPath of ['nested/', 'nested\\']) {
      const result = await processSourceDirectory(
        root, { path: root, folder: 'folder', ignoredPaths: [ignoredPath] },
        target, new Map(), new BlobService()
      );
      expect(result.totalProcessed).toBe(0);
    }
    const generatedRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-test-'));
    tmpDirs.push(generatedRoot);
    fs.writeFileSync(path.join(generatedRoot, 'nested#excluded.md'), '# Excluded\n\nContent.');
    fs.writeFileSync(path.join(generatedRoot, 'included#guide.md'), '# Included\n\nContent.');
    for (const ignoredPath of ['nested/', 'nested\\']) {
      const generated = await processSourceDirectory(
        generatedRoot, {
          path: generatedRoot, folder: 'folder', ignoredPaths: [ignoredPath], isGenerated: true
        },
        target, new Map(), new BlobService()
      );
      expect(generated.totalProcessed).toBe(1);
      expect(generated.changedFiles.map(file => file.filename)).toEqual(['included#guide.md']);
      expect(generated.changedFiles[0].content).toContain('# Included');
    }
  });

  it('keeps excluding root reference files and dated release notes', async () => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-test-'));
    tmpDirs.push(root);
    for (const relativePath of ['reference/guide.md', 'references/guide.md', 'release-2026-11-09.md', 'guide.md']) {
      const file = path.join(root, relativePath);
      fs.mkdirSync(path.dirname(file), { recursive: true });
      fs.writeFileSync(file, '# Guide\n\nContent.');
    }
    const target = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-test-'));
    tmpDirs.push(target);
    for (const citationRoot of [undefined, root]) {
      const result = await processSourceDirectory(
        root, { path: root, folder: 'folder' }, target, new Map(), new BlobService(), citationRoot
      );
      expect(result.totalProcessed).toBe(1);
      expect(result.changedFiles.map(file => file.filename)).toEqual(['guide.md']);
    }
  });

  it.each([
    '../typespec_docs/qa-proof.md',
    '../../escaped.txt',
    '..\\typespec_docs\\qa-proof.md',
    'nested/../escaped.md',
    '/escaped.txt',
    'C:\\escaped.txt',
    '.',
    'sub//file.md',
    'sub/file.md/',
  ])('rejects unsafe permalink %j without writing outside the target directory', async (permalink) => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-sec-'));
    tmpDirs.push(root);
    const sourceDir = path.join(root, 'source');
    const alloyTargetDir = path.join(root, 'temp_docs', 'alloy_framework_docs');
    const siblingTargetDir = path.join(root, 'temp_docs', 'typespec_docs');
    fs.mkdirSync(sourceDir, { recursive: true });
    fs.mkdirSync(alloyTargetDir, { recursive: true });
    fs.mkdirSync(siblingTargetDir, { recursive: true });

    const mdFile = path.join(sourceDir, 'doc.md');
    fs.writeFileSync(
      mdFile,
      `---\ntitle: Traversal sentinel\npermalink: ${permalink}\n---\nBenign body.\n`
    );

    const source = { path: '', folder: 'alloy_framework_docs', fileNameLowerCase: true } as any;
    expect(() => processMarkdownFile(mdFile, source, sourceDir)).toThrow(/Invalid output filename/);

    await expect(
      processSourceDirectory(sourceDir, source, alloyTargetDir, new Map(), new BlobService())
    ).rejects.toThrow(/Invalid output filename/);

    expect(fs.existsSync(path.join(siblingTargetDir, 'qa-proof.md'))).toBe(false);
    expect(fs.existsSync(path.join(root, 'escaped.txt'))).toBe(false);
  });

  it('rejects symlink escapes and contains valid nested permalinks within targetDir and blob namespace', async () => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-sec-'));
    tmpDirs.push(root);
    const sourceDir = path.join(root, 'source');
    const outsideDir = path.join(root, 'outside');
    const targetDir = path.join(root, 'temp_docs', 'alloy_framework_docs');
    fs.mkdirSync(sourceDir, { recursive: true });
    fs.mkdirSync(outsideDir, { recursive: true });
    fs.mkdirSync(targetDir, { recursive: true });

    // Valid nested relative permalink stays inside targetDir and its blob namespace.
    const validFile = path.join(sourceDir, 'valid.md');
    fs.writeFileSync(validFile, '---\ntitle: Valid Nested\npermalink: guides/SubPage.md\n---\nHello.\n');
    const source = { path: '', folder: 'alloy_framework_docs', fileNameLowerCase: true } as any;
    const validResult = await processSourceDirectory(
      sourceDir, source, targetDir, new Map(), new BlobService()
    );
    expect(validResult.changedFiles.map(f => ({ filename: f.filename, blobPath: f.blobPath }))).toEqual([
      { filename: 'guides/SubPage.md', blobPath: 'alloy_framework_docs/guides/subpage.md' }
    ]);
    expect(fs.existsSync(path.join(targetDir, 'guides', 'SubPage.md'))).toBe(true);

    // Symlinked directory inside targetDir pointing outside targetDir must be rejected.
    fs.symlinkSync(outsideDir, path.join(targetDir, 'linked'), process.platform === 'win32' ? 'junction' : 'dir');
    fs.writeFileSync(validFile, '---\ntitle: Symlink Escape\npermalink: linked/escaped.md\n---\nHello.\n');
    await expect(
      processSourceDirectory(sourceDir, source, targetDir, new Map(), new BlobService())
    ).rejects.toThrow(/escapes target directory/);
    expect(fs.existsSync(path.join(outsideDir, 'escaped.md'))).toBe(false);

    // Source file outside sourceDir must be rejected.
    const outsideSource = path.join(outsideDir, 'secret.md');
    fs.writeFileSync(outsideSource, '---\ntitle: Outside\npermalink: out.md\n---\nSecret.\n');
    expect(() => processMarkdownFile(outsideSource, source, sourceDir)).toThrow(/escapes source directory/);
  });

  it('enforces scanRoot containment when citationRoot is broader while preserving citationRoot-relative paths and metadata', () => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-sec-'));
    tmpDirs.push(root);
    const docsDir = path.join(root, 'documentation');
    fs.mkdirSync(docsDir, { recursive: true });
    const includedFile = path.join(docsDir, 'guide.md');
    const unselectedFile = path.join(root, 'unselected.md');
    fs.writeFileSync(includedFile, '# Guide\n\nContent.');
    fs.writeFileSync(unselectedFile, '# Unselected\n\nSecret.');

    const source = {
      path: docsDir,
      folder: 'folder',
      metadata: { scope: 'branded' },
      overrides: [{
        pattern: 'documentation/*.md',
        metadata: { scope: 'branded', service_type: 'management-plane' }
      }]
    } as any;

    // File inside scanRoot succeeds with citationRoot-relative filename and metadata.
    const valid = processMarkdownFile(includedFile, source, root, docsDir);
    expect(valid.filename).toBe('documentation#guide.md');
    expect(valid.blobPath).toBe('folder/documentation#guide.md');
    expect(valid.metadata).toEqual({ scope: 'branded', service_type: 'management-plane' });

    // File inside citationRoot but outside scanRoot must be rejected.
    expect(() => processMarkdownFile(unselectedFile, source, root, docsDir)).toThrow(/escapes scan directory/);
  });

  it('rejects symlinks resolving outside scanRoot even when inside citationRoot', async (ctx) => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-sec-'));
    tmpDirs.push(root);
    const docsDir = path.join(root, 'documentation');
    const targetDir = path.join(root, 'temp_docs', 'folder');
    fs.mkdirSync(docsDir, { recursive: true });
    fs.mkdirSync(targetDir, { recursive: true });

    const unselectedFile = path.join(root, 'unselected.md');
    fs.writeFileSync(unselectedFile, '# Unselected\n\nContent.');

    const aliasPath = path.join(docsDir, 'alias.md');
    try {
      fs.symlinkSync(unselectedFile, aliasPath, 'file');
    } catch (error) {
      if (process.platform === 'win32' && (error as NodeJS.ErrnoException).code === 'EPERM') {
        ctx.skip();
      }
      throw error;
    }

    const source = { path: docsDir, folder: 'folder' } as any;

    // Directory scan rejects symlink pointing outside scanRoot (docsDir) even though target is inside citationRoot (root).
    await expect(
      processSourceDirectory(docsDir, source, targetDir, new Map(), new BlobService(), root)
    ).rejects.toThrow(/escapes scan directory/);

    // Single-file source symlink pointing outside its parent scanRoot (docsDir) must also be rejected.
    await expect(
      processSourceDirectory(aliasPath, source, targetDir, new Map(), new BlobService(), root)
    ).rejects.toThrow(/Symbolic link not allowed/);

    expect(fs.readdirSync(targetDir)).toEqual([]);
  });

  it('rejects symlinked single-file source aliases and preserves lexical path for valid sources', async (ctx) => {
    const workingDir = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-sec-'));
    const outsideDir = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-outside-'));
    tmpDirs.push(workingDir, outsideDir);

    const repoRoot = path.join(workingDir, 'docs', 'repo');
    const docsDir = path.join(repoRoot, 'documentation');
    const targetDir = path.join(workingDir, 'temp_docs', 'folder');
    fs.mkdirSync(docsDir, { recursive: true });
    fs.mkdirSync(targetDir, { recursive: true });

    const validRelPath = 'docs/repo/documentation/guide.md';
    fs.writeFileSync(path.join(workingDir, validRelPath), '# Guide\n\nContent.');
    const unselectedFile = path.join(repoRoot, 'unselected.md');
    const outsideFile = path.join(outsideDir, 'secret.md');
    fs.writeFileSync(unselectedFile, '# Unselected\n\nContent.');
    fs.writeFileSync(outsideFile, '# Secret\n\nContent.');

    // Valid non-symlink source returns the lexical path under canonical workingDir.
    expect(resolveContainedSourcePath(workingDir, validRelPath)).toBe(
      path.resolve(fs.realpathSync(workingDir), validRelPath)
    );

    const aliasRelPath = 'docs/repo/documentation/alias.md';
    const aliasPath = path.join(workingDir, aliasRelPath);
    const outsideAliasRelPath = 'docs/repo/documentation/outside.md';
    const outsideAliasPath = path.join(workingDir, outsideAliasRelPath);
    try {
      fs.symlinkSync(unselectedFile, aliasPath, 'file');
      fs.symlinkSync(outsideFile, outsideAliasPath, 'file');
    } catch (error) {
      if (process.platform === 'win32' && (error as NodeJS.ErrnoException).code === 'EPERM') {
        ctx.skip();
      }
      throw error;
    }

    // Both outside-workingDir and inside-citationRoot single-file symlinks must be rejected.
    expect(() => resolveContainedSourcePath(workingDir, outsideAliasRelPath)).toThrow(/Symbolic link not allowed/);
    expect(() => resolveContainedSourcePath(workingDir, aliasRelPath)).toThrow(/Symbolic link not allowed/);

    const source = { path: aliasRelPath, folder: 'folder', citationRoot: 'docs/repo' } as any;
    await expect(
      processSourceDirectory(aliasPath, source, targetDir, new Map(), new BlobService(), fs.realpathSync(repoRoot))
    ).rejects.toThrow(/Symbolic link not allowed/);

    expect(fs.readdirSync(targetDir)).toEqual([]);
  });

  it('rejects symlinked configured directories and parent components within citationRoot', async (ctx) => {
    const workingDir = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-sec-'));
    tmpDirs.push(workingDir);

    const repoRoot = path.join(workingDir, 'docs', 'repo');
    const unselectedDir = path.join(repoRoot, 'unselected');
    const unselectedNestedDir = path.join(unselectedDir, 'nested');
    const targetDir = path.join(workingDir, 'temp_docs', 'folder');
    fs.mkdirSync(unselectedNestedDir, { recursive: true });
    fs.mkdirSync(targetDir, { recursive: true });

    const unselectedDoc = path.join(unselectedDir, 'secret.md');
    const unselectedNestedDoc = path.join(unselectedNestedDir, 'deep.md');
    fs.writeFileSync(unselectedDoc, '# Unselected\n\nSecret.');
    fs.writeFileSync(unselectedNestedDoc, '# Unselected Nested\n\nSecret.');

    const linkedDocsRelPath = 'docs/repo/documentation';
    const linkedDocsDir = path.join(workingDir, linkedDocsRelPath);
    try {
      fs.symlinkSync(unselectedDir, linkedDocsDir, process.platform === 'win32' ? 'junction' : 'dir');
    } catch (error) {
      if (process.platform === 'win32' && (error as NodeJS.ErrnoException).code === 'EPERM') {
        ctx.skip();
      }
      throw error;
    }

    // resolveContainedSourcePath rejects both a symlinked configured directory and paths beneath it.
    expect(() => resolveContainedSourcePath(workingDir, linkedDocsRelPath)).toThrow(/Symbolic link not allowed/);
    expect(() => resolveContainedSourcePath(workingDir, `${linkedDocsRelPath}/nested`)).toThrow(/Symbolic link not allowed/);
    expect(() => resolveContainedSourcePath(workingDir, `${linkedDocsRelPath}/secret.md`)).toThrow(/Symbolic link not allowed/);

    const source = { path: linkedDocsRelPath, folder: 'folder', citationRoot: 'docs/repo' } as any;

    // processSourceDirectory rejects a symlinked sourceDir (with or without citationRoot) and paths beneath a symlinked parent.
    await expect(
      processSourceDirectory(linkedDocsDir, source, targetDir, new Map(), new BlobService(), repoRoot)
    ).rejects.toThrow(/Symbolic link not allowed/);
    await expect(
      processSourceDirectory(path.join(linkedDocsDir, 'nested'), source, targetDir, new Map(), new BlobService(), repoRoot)
    ).rejects.toThrow(/Symbolic link not allowed/);
    await expect(
      processSourceDirectory(linkedDocsDir, source, targetDir, new Map(), new BlobService())
    ).rejects.toThrow(/Symbolic link not allowed/);

    // processMarkdownFile rejects a symlinked scanRoot and a scanRoot beneath a symlinked component inside citationRoot.
    expect(() => processMarkdownFile(path.join(linkedDocsDir, 'secret.md'), source, repoRoot, linkedDocsDir))
      .toThrow(/Symbolic link not allowed/);
    expect(() => processMarkdownFile(
      path.join(linkedDocsDir, 'nested', 'deep.md'),
      source,
      fs.realpathSync(repoRoot),
      path.join(linkedDocsDir, 'nested')
    )).toThrow(/Symbolic link not allowed/);

    expect(fs.readdirSync(targetDir)).toEqual([]);
  });

  afterAll(() => {
    for (const dir of tmpDirs) {
      try { fs.rmSync(dir, { recursive: true, force: true }); } catch { /* ignore */ }
    }
  });
});
