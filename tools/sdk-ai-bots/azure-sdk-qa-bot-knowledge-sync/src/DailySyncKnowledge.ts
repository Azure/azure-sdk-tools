import * as os from 'os';
import * as fs from 'fs';
import * as path from 'path';
import { execFileSync } from 'child_process';
import { AzureCliCredential, ChainedTokenCredential, ManagedIdentityCredential } from '@azure/identity';
import { BlobService } from './services/StorageService';
import { SpectorCaseProcessor } from './services/SpectorCaseProcessor';
import { ConfigurationLoader, DocumentationSource, Metadata, RepositoryConfig } from './services/ConfigurationLoader';
import { SearchService } from './services/SearchService';
import { MetadataResolver } from './services/MetadataResolver';
import { TypeSpecProcessor } from './services/TypeSpecProcessor';
import { SampleProcessor } from './services/SampleProcessor';
import { AlloySampleProcessor } from './services/AlloySampleProcessor';
import { getGitHubEnvironment } from './services/GitHubAuthentication';

/**
 * Daily sync knowledge function that processes documentation from various repositories
 * and uploads processed content to blob storage for the Azure SDK QA Bot.
 * 
 * This function:
 * 1. Loads configuration from knowledge-config.json
 * 2. Clones/updates multiple documentation repositories
 * 3. Processes markdown files to extract content
 * 4. Uploads processed content to Azure Blob Storage
 * 5. Cleans up temporary files
 * 
 * Triggered daily via timer or manually via HTTP request
 */


// Model for processed markdown file result
interface ProcessedMarkdownFile {
    filename: string;
    content: string;
    blobPath: string;
    isValid: boolean; // Indicates if the file should be processed further
    metadata?: Metadata;
}

// Result interface for source directory processing
interface ProcessSourceDirectoryResult {
    totalProcessed: number;
    changedDocuments: number;
    unchangedDocuments: number;
    changedFiles: ProcessedMarkdownFile[];  // Files that changed and need to be uploaded/updated
    metadataChangedFiles: ProcessedMarkdownFile[]; // Files with metadata-only changes - upload only, no index deletion
    unchangedFiles: ProcessedMarkdownFile[]; // Files that didn't change
}

/**
 * Resolve the canonical path for an existing or not-yet-created filesystem path,
 * rejecting dangling symlinks along the path.
 */
function resolveCanonicalPath(targetPath: string): string {
    const resolved = path.resolve(targetPath);
    const missingSegments: string[] = [];
    let current = resolved;

    while (true) {
        try {
            const stat = fs.lstatSync(current);
            if (stat.isSymbolicLink() && !fs.existsSync(current)) {
                throw new Error(`Dangling symbolic link in path: ${current}`);
            }
            const canonicalBase = fs.realpathSync(current);
            return missingSegments.length > 0
                ? path.join(canonicalBase, ...missingSegments)
                : canonicalBase;
        } catch (error) {
            if ((error as NodeJS.ErrnoException).code !== 'ENOENT') {
                throw error;
            }
            const parent = path.dirname(current);
            if (parent === current) {
                return resolved;
            }
            missingSegments.unshift(path.basename(current));
            current = parent;
        }
    }
}

function isWithinDirectory(canonicalRoot: string, canonicalTarget: string): boolean {
    const relative = path.relative(canonicalRoot, canonicalTarget);
    return Boolean(relative)
        && relative !== '..'
        && !relative.startsWith(`..${path.sep}`)
        && !path.isAbsolute(relative);
}

function validateNamespaceFolder(folder: string): string {
    if (
        !folder
        || !folder.trim()
        || folder.includes('\0')
        || folder === '.'
        || folder === '..'
        || /[/\\]/.test(folder)
        || /^[a-zA-Z]:/.test(folder)
    ) {
        throw new Error(`Invalid documentation folder namespace: ${folder}`);
    }
    return folder;
}

function validateRelativePath(relativePath: string, label: string, allowBackslash = false): string {
    if (
        !relativePath
        || !relativePath.trim()
        || relativePath.includes('\0')
        || path.isAbsolute(relativePath)
        || relativePath.startsWith('/')
        || (allowBackslash ? relativePath.startsWith('\\') : relativePath.includes('\\'))
        || /^[a-zA-Z]:/.test(relativePath)
    ) {
        throw new Error(`Invalid ${label}: ${relativePath}`);
    }

    const segments = relativePath.split(allowBackslash ? /[/\\]/ : '/');
    if (segments.some(segment => segment === '' || segment === '.' || segment === '..')) {
        throw new Error(`Invalid ${label}: ${relativePath}`);
    }

    return relativePath;
}

function resolveContainedPath(
    canonicalRoot: string,
    relativePath: string,
    label: string,
    allowBackslash = false
): string {
    const safeRelativePath = validateRelativePath(relativePath, label, allowBackslash);
    const canonicalCandidatePath = resolveCanonicalPath(path.resolve(canonicalRoot, safeRelativePath));

    if (!isWithinDirectory(canonicalRoot, canonicalCandidatePath)) {
        throw new Error(`Path escapes target directory (${label}): ${relativePath}`);
    }

    return canonicalCandidatePath;
}

function assertNoSymlinkComponents(
    trustedBaseDir: string | undefined,
    targetPath: string,
    label: string
): void {
    const resolvedTarget = path.resolve(targetPath);

    if (trustedBaseDir) {
        const resolvedBase = path.resolve(trustedBaseDir);
        let walkBase = resolvedBase;
        let relative = path.relative(resolvedBase, resolvedTarget);

        if (relative === '..' || relative.startsWith(`..${path.sep}`) || path.isAbsolute(relative)) {
            const canonicalBase = resolveCanonicalPath(resolvedBase);
            const canonicalRelative = path.relative(canonicalBase, resolvedTarget);
            if (
                canonicalRelative !== '..'
                && !canonicalRelative.startsWith(`..${path.sep}`)
                && !path.isAbsolute(canonicalRelative)
            ) {
                walkBase = canonicalBase;
                relative = canonicalRelative;
            } else {
                const tail: string[] = [];
                let ancestor = resolvedTarget;
                while (true) {
                    if (resolveCanonicalPath(ancestor) === canonicalBase) {
                        const ancestorStat = fs.lstatSync(ancestor, { throwIfNoEntry: false });
                        if (ancestorStat?.isSymbolicLink()) {
                            throw new Error(`Symbolic link not allowed in ${label}: ${ancestor}`);
                        }
                        walkBase = ancestor;
                        relative = tail.join(path.sep);
                        break;
                    }
                    const parent = path.dirname(ancestor);
                    if (parent === ancestor) {
                        break;
                    }
                    tail.unshift(path.basename(ancestor));
                    ancestor = parent;
                }
            }
        }

        if (relative !== '..' && !relative.startsWith(`..${path.sep}`) && !path.isAbsolute(relative)) {
            if (!relative) {
                const stat = fs.lstatSync(resolvedTarget, { throwIfNoEntry: false });
                if (stat?.isSymbolicLink()) {
                    throw new Error(`Symbolic link not allowed in ${label}: ${resolvedTarget}`);
                }
                return;
            }

            let current = walkBase;
            for (const segment of relative.split(path.sep)) {
                current = path.join(current, segment);
                const stat = fs.lstatSync(current, { throwIfNoEntry: false });
                if (stat?.isSymbolicLink()) {
                    throw new Error(`Symbolic link not allowed in ${label}: ${current}`);
                }
            }
            return;
        }
    }

    const stat = fs.lstatSync(resolvedTarget, { throwIfNoEntry: false });
    if (stat?.isSymbolicLink()) {
        throw new Error(`Symbolic link not allowed in ${label}: ${resolvedTarget}`);
    }
}

export function resolveContainedSourcePath(
    workingDir: string,
    sourcePath: string
): string {
    const canonicalWorkingDir = resolveCanonicalPath(workingDir);
    const safeSourcePath = validateRelativePath(sourcePath, 'source path', true);
    const lexicalSourcePath = path.resolve(canonicalWorkingDir, safeSourcePath);
    assertNoSymlinkComponents(canonicalWorkingDir, lexicalSourcePath, 'source path');
    resolveContainedPath(canonicalWorkingDir, safeSourcePath, 'source path', true);
    return lexicalSourcePath;
}

function resolveContainedBlobPath(folder: string, fileName: string): string {
    const safeFolder = validateNamespaceFolder(folder);
    const safeFileName = validateRelativePath(fileName, 'blob file name');
    return `${safeFolder}/${safeFileName}`;
}

/**
 * Core processing logic for daily sync knowledge
 */
export async function processDailySyncKnowledge(): Promise<void> {
    const workingDir = fs.mkdtempSync(path.join(os.tmpdir(), 'knowledge-sync-'));
    const canonicalWorkingDir = resolveCanonicalPath(workingDir);
    const docsDir = path.join(canonicalWorkingDir, 'docs');
    const tempDocsDir = path.join(canonicalWorkingDir, 'temp_docs');
    
    // Initialize services
    try {
        const blobService = new BlobService();
        const searchService = new SearchService();
        // Load configuration
        console.log('Loading knowledge configuration...');
        const documentationSources = ConfigurationLoader.getDocumentationSources();
        
        // Create working directories
        fs.mkdirSync(docsDir, { recursive: true });

        console.log('Setting up documentation repositories...');
        
        // Setup documentation repositories
        await setupDocumentationRepositories(docsDir);

        console.log('Preprocessing spector cases...');
        
        // Preprocess spector cases
        await preprocessSpectorCases(docsDir);

        console.log(`processing typespec-azure-resource-manager library`);
        processTypeSpec(docsDir, "typespec-azure/packages/typespec-azure-resource-manager/lib");

        console.log(`processing typespec-azure samples`);
        processSamples(docsDir, "typespec-azure/packages/samples/specs");

        console.log(`processing alloy framework samples`);
        processAlloySamples(docsDir, "alloy/samples");

        console.log('Processing documentation sources...');
        
        console.log('Loading existing blob metadata for change detection...');
        // Load existing blob metadata for change detection
        const existingBlobs = await blobService.listBlobs();

        let totalProcessed = 0;
        let changedDocuments = 0;
        let unchangedDocuments = 0;
        const allChangedFiles: ProcessedMarkdownFile[] = [];
        const allMetadataChangedFiles: ProcessedMarkdownFile[] = [];
        const allUnchangedFiles: ProcessedMarkdownFile[] = [];
        
        // Process each documentation source
        for (const source of documentationSources) {
            const safeFolder = validateNamespaceFolder(source.folder);
            const sourceDir = resolveContainedSourcePath(canonicalWorkingDir, source.path);
            const citationRoot = source.citationRoot
                ? resolveContainedPath(canonicalWorkingDir, source.citationRoot, 'citation root', true)
                : undefined;
            const targetDir = resolveContainedPath(tempDocsDir, safeFolder, 'target folder');
            
            if (!fs.existsSync(sourceDir)) {
                console.warn(`Source directory not found: ${sourceDir}`);
                continue;
            }
            
            // Create target directory
            fs.mkdirSync(targetDir, { recursive: true });
            
            // Create release notes index
            try {
                await createReleaseNotesIndex(source, sourceDir, targetDir);
            } catch (error) {
                console.error(`Error creating release notes index: ${error}`);
                throw error;
            }
            
            // Process files in source directory
            try {
                const result = await processSourceDirectory(
                    sourceDir, 
                    source, 
                    targetDir, 
                    existingBlobs,
                    blobService,
                    citationRoot
                );
                
                totalProcessed += result.totalProcessed;
                changedDocuments += result.changedDocuments;
                unchangedDocuments += result.unchangedDocuments;
                allMetadataChangedFiles.push(...result.metadataChangedFiles);
                allChangedFiles.push(...result.changedFiles);
                allUnchangedFiles.push(...result.unchangedFiles);
            } catch (error) {
                console.error(`Error processing source directory: ${error}`);
                throw error;
            }
        }

        console.log(`Processing completed: ${totalProcessed} total, ${changedDocuments} changed, ${unchangedDocuments} unchanged`);
        console.log(`Files that changed: ${allChangedFiles.length}, Files that remained unchanged: ${allUnchangedFiles.length}`);

        // Delete the AI Search index for changed files
        await deleteAISearchIndex(searchService, allChangedFiles);

        // Upload files to blob storage (only for changed documents)
        await uploadFilesToBlobStorage(allChangedFiles.concat(allMetadataChangedFiles));
        
        // Clean up expired blobs
        await cleanupExpiredBlobs(allChangedFiles.concat(allUnchangedFiles).concat(allMetadataChangedFiles));

        // Trigger AI Search to reindex the knowledge base so the updated blobs are picked up
        await searchService.runIndexer();

        console.log('Daily sync knowledge processing completed');

    } finally {
        // Cleanup working directory
        if (fs.existsSync(workingDir)) {
            fs.rmSync(workingDir, { recursive: true, force: true });
        }
    }
}

/**
 * Delete AI Search index for changed files
 */
async function deleteAISearchIndex(searchService: SearchService, changeFiles: ProcessedMarkdownFile[]) {
    for (const processed of changeFiles) {
        // Delete existing chunks from AI Search if document title exists
        try {
            await searchService.deleteDocumentChunksByFileName(processed.filename);
            console.log(`Deleted AI search chunks for: "${processed.blobPath}"`);
        } catch (error) {
            console.warn(`Failed to delete chunks for: "${processed.blobPath}": ${error instanceof Error ? error.message : 'Unknown error'}`);
        }
    }
}

/**
 * Get authenticated URL for repository cloning
 */
function getAuthenticatedUrl(repo: RepositoryConfig): string {
    if (repo.authType === 'public') {
        return repo.url;
    }
    
    if (repo.authType === 'token') {
        console.log(`Using token authentication for ${repo.name}`);
        return repo.url;
    }
    
    return repo.url;
}

/**
 * Setup documentation repositories by cloning or updating them
 */
export async function setupDocumentationRepositories(docsDir: string): Promise<void> {
    // Configure git to use HTTP/1.1 globally to avoid HTTP/2 stream issues
    try {
        execFileSync('git', ['config', '--global', 'http.version', 'HTTP/1.1'], { stdio: 'pipe', shell: false });
        console.log('Configured git to use HTTP/1.1 globally');
    } catch (error) {
        console.warn('Failed to configure git HTTP version, continuing anyway:', error);
    }
    
    // Load repository configurations from the config file
    const repositories = ConfigurationLoader.getRepositoryConfigs();
    const resolvedDocsDir = path.resolve(docsDir);
    
    for (const repo of repositories) {
        try {
            console.log(`Setting up ${repo.name}...`);
            const repoPath = path.resolve(resolvedDocsDir, repo.path);
            const relativeRepoPath = path.relative(resolvedDocsDir, repoPath);
            if (!relativeRepoPath || relativeRepoPath === '..' || relativeRepoPath.startsWith(`..${path.sep}`) || path.isAbsolute(relativeRepoPath)) {
                throw new Error(`Invalid repository path: ${repo.path}`);
            }
            
            // Get authenticated URL if required
            const cloneUrl = getAuthenticatedUrl(repo);
            let env = process.env;
            if (repo.authType === 'token') {
                env = await getGitHubEnvironment(repo.url, repo.token);
            }
            if (repo.authType === 'azure-devops') {
                const scope = process.env.ADO_RESOURCE_SCOPE;
                if (!scope) throw new Error('ADO_RESOURCE_SCOPE is required for Azure DevOps checkout');
                const credential = new ChainedTokenCredential(
                    new ManagedIdentityCredential({ clientId: process.env.AZURE_CLIENT_ID }),
                    new AzureCliCredential()
                );
                const token = await credential.getToken(scope);
                if (!token) throw new Error('No Azure DevOps access token');
                // Keep the bearer out of command strings, URLs, and persisted Git configuration.
                env = {
                    ...process.env,
                    GIT_CONFIG_COUNT: '1',
                    GIT_CONFIG_KEY_0: `http.${repo.url}.extraheader`,
                    GIT_CONFIG_VALUE_0: `Authorization: Bearer ${token.token}`
                };
            }

            if (repo.sparseCheckout) {
                if (!repo.branch || repo.branch.startsWith('-')) {
                    throw new Error(`Invalid repository branch: ${repo.branch}`);
                }

                // Use sparse checkout for large repositories
                execFileSync('git', ['clone', '--filter=blob:none', '--sparse', '--', cloneUrl, repo.path], {
                    cwd: resolvedDocsDir,
                    stdio: 'pipe',
                    env,
                    shell: false
                });
                execFileSync('git', ['config', 'core.sparseCheckout', 'true'], {
                    cwd: repoPath,
                    stdio: 'pipe',
                    env,
                    shell: false
                });
                
                const sparseCheckoutFile = path.join(repoPath, '.git/info/sparse-checkout');
                fs.writeFileSync(sparseCheckoutFile, repo.sparseCheckout.join('\n'));

                execFileSync('git', ['checkout', repo.branch], {
                    cwd: repoPath,
                    stdio: 'pipe',
                    env,
                    shell: false
                });
            } else {
                execFileSync('git', ['clone', '--', cloneUrl, repo.path], {
                    cwd: resolvedDocsDir,
                    stdio: 'pipe',
                    env,
                    shell: false
                });
            }
            console.log(`${repo.name} setup completed`);
        } catch {
            // Raw subprocess errors can contain credentials from the child environment.
            const setupError = new Error(`Repository setup failed: ${repo.name}`);
            console.error(setupError.message);
            throw setupError;
        }
    }
}

/**
 * Process files in a source directory
 */
export async function processSourceDirectory(
    sourceDir: string,
    source: DocumentationSource,
    targetDir: string,
    existingBlobs: Map<string, any>,
    blobService: BlobService,
    citationRoot?: string
): Promise<ProcessSourceDirectoryResult> {
    validateNamespaceFolder(source.folder);
    const canonicalTargetDir = resolveCanonicalPath(targetDir);

    let totalProcessed = 0;
    let changedDocuments = 0;
    let unchangedDocuments = 0;
    const changedFiles: ProcessedMarkdownFile[] = [];
    const metadataChangedFiles: ProcessedMarkdownFile[] = [];
    const unchangedFiles: ProcessedMarkdownFile[] = [];
    
    // Helper function to process a single file
    const processSingleFile = (fullPath: string, fileSourceDir: string, scanRoot?: string): void => {
        totalProcessed++;
        
        try {
            const processed = processMarkdownFile(fullPath, source, fileSourceDir, scanRoot);
            
            if (!processed.isValid) {
                return;
            }
            // Prepare blob metadata for comparison
            let blobMetadata: Record<string, string> | undefined;
            if (processed.metadata) {
                blobMetadata = {
                    scope: processed.metadata.scope
                };
                if (processed.metadata.service_type) {
                    blobMetadata.service_type = processed.metadata.service_type;
                }
            }

            // Check if content or metadata has changed
            const contentChanged = blobService.hasContentChanged(processed.blobPath, processed.content, existingBlobs);
            const metadataChanged = blobService.hasMetadataChanged(processed.blobPath, blobMetadata, existingBlobs);

            if (contentChanged || metadataChanged) {
                if (contentChanged) {
                    console.log(`Content changed for: ${processed.blobPath}`);
                    changedDocuments++;
                    changedFiles.push(processed);
                    
                    const targetFilePath = resolveContainedPath(canonicalTargetDir, processed.filename, 'output filename');
                    fs.mkdirSync(path.dirname(targetFilePath), { recursive: true });
                    fs.writeFileSync(targetFilePath, processed.content);
                } else {
                    console.log(`Metadata changed for: ${processed.blobPath}`);
                    metadataChangedFiles.push(processed);
                }
            } else {
                console.log(`File unchanged for: ${processed.blobPath}`);
                unchangedDocuments++;
                unchangedFiles.push(processed);
            }
        } catch (error) {
            console.error(`Error processing file ${fullPath}:`, error);
            throw error;
        }
    };
    
    // Check if sourceDir is actually a file on the filesystem
    assertNoSymlinkComponents(citationRoot, sourceDir, 'source directory');
    const isFile = fs.existsSync(sourceDir) && fs.statSync(sourceDir).isFile();
    const scanRoot = isFile ? path.dirname(sourceDir) : sourceDir;
    
    if (isFile) {
        processSingleFile(sourceDir, citationRoot ?? scanRoot, scanRoot);
        
        return { totalProcessed, changedDocuments, unchangedDocuments, changedFiles, metadataChangedFiles, unchangedFiles };
    }
    
    async function walkDirectory(dir: string): Promise<void> {
        const entries = fs.readdirSync(dir, { withFileTypes: true });
        
        for (const entry of entries) {
            const fullPath = path.join(dir, entry.name);
            
            if (entry.isDirectory()) {
                await walkDirectory(fullPath);
            } else if (entry.name.endsWith('.md') || entry.name.endsWith('.mdx')) {
                const relativePath = path.relative(sourceDir, fullPath);

                // Skip ignored paths
                if (source.ignoredPaths) {
                    if (source.isGenerated) {
                        if (source.ignoredPaths.some(p => entry.name.startsWith(p.replace(/[\\/]/g, "#")))) continue;
                    } else {
                        if (source.ignoredPaths.some(p =>
                            relativePath.replace(/\\/g, '/').startsWith(p.replace(/\\/g, '/'))
                        )) continue;
                    }
                }

                // Skip root reference files and dated release notes (release-YYYY-MM-DD)
                const citationRelativePath = path.relative(citationRoot ?? sourceDir, fullPath);
                if (citationRelativePath.startsWith('reference') || /^release-\d{4}-\d{2}-\d{2}\.(md|mdx)$/.test(entry.name)) {
                    continue;
                }
                
                processSingleFile(fullPath, citationRoot ?? scanRoot, scanRoot);
            }
        }
    }
    
    await walkDirectory(sourceDir);
    
    return {
        totalProcessed, 
        changedDocuments, 
        unchangedDocuments, 
        changedFiles, 
        metadataChangedFiles,
        unchangedFiles 
    };
}

/**
 * Create release notes index with content from the 10 most recent release notes
 */
async function createReleaseNotesIndex(
    source: DocumentationSource,
    sourceDir: string,
    targetDir: string
): Promise<void> {
    // Path to release notes directory
    const releaseNotesDir = path.join(sourceDir, 'release-notes');
    
    // Check if release notes directory exists
    if (!fs.existsSync(releaseNotesDir)) {
        console.log(`Release notes directory not found for ${source.folder}, skipping index creation`);
        return;
    }
    
    const releaseFiles: string[] = [];
    
    function walkReleaseNotes(dir: string): void {
        const entries = fs.readdirSync(dir, { withFileTypes: true });
        
        for (const entry of entries) {
            const fullPath = path.join(dir, entry.name);
            
            if (entry.isDirectory()) {
                walkReleaseNotes(fullPath);
            } else {
                // Match files with pattern release-YYYY-MM-DD.md or release-YYYY-MM-DD.mdx
                if (/release-\d{4}-\d{2}-\d{2}\.(md|mdx)$/.test(entry.name)) {
                    releaseFiles.push(fullPath);
                }
            }
        }
    }
    
    walkReleaseNotes(releaseNotesDir);
    
    // Sort files by date (newest first)
    releaseFiles.sort((a, b) => {
        const dateA = extractDateFromFilename(a);
        const dateB = extractDateFromFilename(b);
        return dateB.getTime() - dateA.getTime();
    });
    
    // Take only the 10 most recent files (or fewer if less than 10 exist)
    const maxFiles = 10;
    const recentReleaseFiles = releaseFiles.slice(0, Math.min(maxFiles, releaseFiles.length));
    
    // Create index content
    const indexTitle = `# ${source.folder} - Recent Version Release Notes\n`;
    const description = `This contains latest release version and changes of ${source.folder}\n\n`;
    let content = indexTitle + description;
    
    // Add content from each release note file
    for (const filePath of recentReleaseFiles) {
        try {
            const fileContent = fs.readFileSync(filePath, 'utf-8');
            
            // Get relative file path for building the release link
            const relFilePath = path.relative(sourceDir, filePath);
            
            // Prepare release link based on the source repository
            let releaseLink = '';
            if (source.folder === 'typespec_docs') {
                releaseLink = `https://typespec.io/docs/${relFilePath}`;
            } else if (source.folder === 'typespec_azure_docs') {
                releaseLink = `https://azure.github.io/typespec-azure/docs/${relFilePath}`;
            }
            
            // Remove file extension from link
            releaseLink = releaseLink.replace(/\.(md|mdx)$/, '');
            
            // Extract title, release date, and version from frontmatter
            const { title, releaseDate, version } = extractReleaseInfo(fileContent);
            
            // Create section header with extracted information and link
            let releaseHeader = `## [version-${title}-${releaseDate}](${releaseLink})\n`;
            if (version) {
                releaseHeader = `## [version-${title}-${releaseDate} (v${version})](${releaseLink})\n`;
            }
            
            // Extract and organize sections
            const sections = extractSections(fileContent);
            
            // Add the release header and sections to content
            content += releaseHeader + sections + '\n';
        } catch (error) {
            console.warn(`Error reading release note file ${filePath}: ${error}`);
            continue;
        }
    }
    
    // Create the index file in the target directory
    const indexPath = path.join(targetDir, 'version-release-notes-index.md');
    fs.writeFileSync(indexPath, content);
    
    console.log(`Created release notes index for ${source.folder}`);
}

/**
 * Extract date from a filename in the format release-YYYY-MM-DD.md
 */
export function extractDateFromFilename(filePath: string): Date {
    const filename = path.basename(filePath);
    const match = filename.match(/release-(\d{4}-\d{2}-\d{2})/);
    
    if (!match) {
        return new Date(0); // Return epoch time if no match found
    }
    
    try {
        return new Date(match[1]);
    } catch {
        return new Date(0); // Return epoch time on error
    }
}

/**
 * Extract release info from release note frontmatter
 */
export function extractReleaseInfo(content: string): { title: string; releaseDate: string; version: string } {
    let title = '';
    let releaseDate = '';
    let version = '';
    
    const frontmatterMatch = content.match(/^---\s*\n([\s\S]*?)\n---\s*/);
    if (!frontmatterMatch) {
        return { title, releaseDate, version };
    }
    
    const frontmatter = frontmatterMatch[1];
    const lines = frontmatter.split('\n');
    
    for (const line of lines) {
        const trimmedLine = line.trim();
        
        if (trimmedLine.startsWith('title:')) {
            title = trimmedLine.substring(6).trim().replace(/^["']|["']$/g, '');
        } else if (trimmedLine.startsWith('releaseDate:')) {
            releaseDate = trimmedLine.substring(12).trim();
        } else if (trimmedLine.startsWith('version:')) {
            version = trimmedLine.substring(8).trim().replace(/^["']|["']$/g, '');
        }
    }
    
    return { title, releaseDate, version };
}

/**
 * Process a single markdown file
 */
export function processMarkdownFile(
    filePath: string,
    source: DocumentationSource,
    sourceDir: string,
    scanRoot?: string
): ProcessedMarkdownFile {
    const safeFolder = validateNamespaceFolder(source.folder);
    const canonicalSourceDir = fs.realpathSync(sourceDir);
    const canonicalFilePath = fs.realpathSync(filePath);
    if (!isWithinDirectory(canonicalSourceDir, canonicalFilePath)) {
        throw new Error(`File path escapes source directory: ${filePath}`);
    }
    if (scanRoot) {
        assertNoSymlinkComponents(sourceDir, scanRoot, 'scan directory');
        const canonicalScanRoot = fs.realpathSync(scanRoot);
        if (canonicalScanRoot !== canonicalSourceDir && !isWithinDirectory(canonicalScanRoot, canonicalFilePath)) {
            throw new Error(`File path escapes scan directory: ${filePath}`);
        }
    }

    const content = fs.readFileSync(canonicalFilePath, 'utf-8');
    
    // Process file content
    const processed = convertMarkdown(content);

    if (!processed.filename) {
        // If no filename was found in frontmatter, generate one from file path
        const relativePath = path.relative(canonicalSourceDir, canonicalFilePath);
        processed.filename = relativePath.replace(/[/\\]/g, '#');
        if (source.folder === 'azure-sdk-guidelines') {
            // Skip processing empty filename case for azure-sdk-guidelines
            return { 
                filename: '',
                content: '',
                blobPath: '',
                isValid: false
            };
        }
        if (source.isGenerated) {
            // remove generated prefix
            processed.filename = processed.filename.replace(/^generated#/, '');
        }
    }

    const safeFilename = validateRelativePath(processed.filename, 'output filename');

    // Create blob path based on source folder and file name
    let fileName = safeFilename;
    if (source.fileNameLowerCase) {
        fileName = fileName.toLowerCase().replace(/\s+/g, '-');
    }
    const blobPath = resolveContainedBlobPath(safeFolder, fileName);
    
    // Resolve metadata if source has metadata configuration
    let metadata: Metadata;
    if (source.metadata) {
        const relativePath = path.relative(canonicalSourceDir, canonicalFilePath);
        metadata = MetadataResolver.resolveMetadata(
            relativePath,
            source.metadata,
            source.overrides
        );
    }
    
    return {
        filename: safeFilename,
        content: processed.content,
        blobPath: blobPath,
        isValid: true,
        metadata: metadata
    };
}

/**
 * Preprocess content to fix Azure AI Search markdown parser issues
 */
export function preprocessContent(content: string): string {
    let processed = content;
    
    // Fix 1: Replace all # at start of lines with // within code blocks
    // This prevents Azure AI Search from treating comments as markdown headers  
    // Use \w+ to require language identifier (avoids matching empty ``` closing delimiters)
    processed = processed.replace(/```(\w+)\s*\n([\s\S]*?)```/g, (match, lang, codeContent) => {
        // Replace # at line start, preserving any following whitespace
        // This handles both "# comment" and "#comment" cases
        const transformedContent = codeContent.replace(/^#(\s*)/gm, '//$1');
        return `\`\`\`${lang}\n${transformedContent}\`\`\``;
    });
    
    // Fix 2: Escape code block delimiters ``` to prevent Azure AI Search parser issues
    // Replace ``` with \`\`\` to display code blocks as literal text
    processed = processed.replace(/```(\w*)/g, '\\`\\`\\`$1');
    
    return processed;
}

/**
 * Convert markdown
 */
export function convertMarkdown(content: string): { filename: string; content: string } {
    let title = '';
    let filename = '';
    let foundTitle = false;
    let inFrontmatter = false;
    let firstContentLine = true;
    
    // Preprocess content to fix Azure AI Search parser issues
    content = preprocessContent(content);
    const lines = content.split('\n');
    const contentLines: string[] = [];
    
    for (const line of lines) {
        // Process frontmatter
        if (line.trim() === '---') {
            if (!inFrontmatter) {
                inFrontmatter = true;
                continue;
            } else {
                inFrontmatter = false;
                continue;
            }
        }
        
        if (inFrontmatter) {
            if (line.startsWith('title:')) {
                title = line.substring(6).trim().replace(/^["']|["']$/g, '');
                foundTitle = true;
            }
            if (line.startsWith('permalink:')) {
                filename = line.substring(10).trim().replace(/^["']|["']$/g, '');
            }
            continue;
        }
        
        // Add title at the beginning of file content
        if (!inFrontmatter && firstContentLine) {
            if (foundTitle) {
                contentLines.push(`# ${title}`, '');
            }
            firstContentLine = false;
        }
        
        // Write non-empty lines or preserve empty lines in content
        if (!inFrontmatter) {
            contentLines.push(line);
        }
    }
    
    return {
        filename,
        content: contentLines.join('\n')
    };
}

/**
 * Extract sections and downgrade headers (kept for release notes processing)
 */
export function extractSections(content: string): string {
    // Remove frontmatter
    const contentWithoutFrontmatter = content.replace(/^---\s*\n[\s\S]*?\n---\s*\n/, '');
    
    // Remove caution blocks
    const contentWithoutCaution = contentWithoutFrontmatter.replace(/:::caution[\s\S]*?:::\s*/g, '');
    
    // Downgrade headers (add one more # to each header)
    const downgradedContent = contentWithoutCaution.replace(/^(#+)\s+(.+)$/gm, '#$1 $2');
    
    return downgradedContent.trim();
}

/**
 * Upload changed files to blob storage using the ProcessedMarkdownFile information
 */
async function uploadFilesToBlobStorage(
    changedFiles: ProcessedMarkdownFile[]
) {
    try {
        const blobService = new BlobService();
        let uploadedCount = 0;
        // Upload only changed files
        for (const file of changedFiles) {
            if (file.isValid) {
                // Prepare blob metadata if it exists
                let blobMetadata: Record<string, string> | undefined;
                
                if (file.metadata) {
                    // Convert metadata to string key-value pairs for blob metadata
                    // Only store scope and service_type as blob metadata
                    blobMetadata = {
                        scope: file.metadata.scope
                    };
                    
                    // Only add service_type if it exists
                    if (file.metadata.service_type) {
                        blobMetadata.service_type = file.metadata.service_type;
                    }
                }
                
                await blobService.putBlob(file.blobPath, file.content, blobMetadata);
                uploadedCount++;
            }
        }

        console.log(`Successfully uploaded ${uploadedCount} changed files to blob storage`);
        return;
    } catch (error) {
        console.error('Error uploading changed files to blob storage:', error);
        throw error;
    }
}

// Blob prefixes retained across daily syncs: static curated assets and the frozen snapshot of
// the archived cloud-and-ai-microsoft/resource-provider-contract repository.
export const PRESERVED_BLOB_PREFIXES = ['static_', 'azure_resource_manager_rpc/'] as const;

export function shouldPreserveBlob(blobPath: string): boolean {
    return PRESERVED_BLOB_PREFIXES.some(prefix => blobPath.startsWith(prefix));
}

/**
 * Clean up expired blobs
 */
async function cleanupExpiredBlobs(currentFiles: ProcessedMarkdownFile[]): Promise<void> {
    try {
        const blobService = new BlobService();

        console.log('Cleaning up expired blobs...');
        
        // Get all existing blobs
        const blobs = await blobService.listBlobs();
        
        // Create a set of current file blob paths for efficient lookup
        const currentFileBlobPaths = new Set(
            currentFiles
                .filter(file => file.isValid)
                .map(file => file.blobPath)
        );
        
        let deletedCount = 0;

        for (const blob of blobs) {
            const blobPath = blob[0];
            // Skip static files and frozen archived-repo snapshots
            if (shouldPreserveBlob(blobPath)) {
                continue;
            }
            
            // Delete if not in current files
            if (!currentFileBlobPaths.has(blobPath)) {
                try {
                    await blobService.deleteBlob(blobPath);
                    deletedCount++;
                } catch (error) {
                    console.warn(`Failed to delete blob ${blobPath}: ${error instanceof Error ? error.message : 'Unknown error'}`);
                }
            }
        }

        console.log(`Cleaned up ${deletedCount} expired blobs`);
    } catch (error) {
        console.error('Error cleaning up expired blobs:', error);
        throw error;
    }
}

/**
 * Preprocess spector cases in the documentation directories
 */
async function preprocessSpectorCases(docsDir: string): Promise<void> {
    console.log('Starting spector case processing...');
    
    try {
        await SpectorCaseProcessor.processSpectorCases(docsDir);
        console.log('Spector case processing completed successfully');
    } catch (error) {
        console.error('Error processing spector cases:', error);
        throw error;
    }
}

/**
 * Process TypeSpec samples into generated markdown
 */
function processSamples(docsDir: string, relativeSamplesDir: string) : void {
    try {
        new SampleProcessor(docsDir, relativeSamplesDir).processSamples();
    } catch (error) {
        console.error(`Error processing typespec samples: ${relativeSamplesDir}`, error);
    }
}

/**
 * Process TypeSpec library
 */
function processTypeSpec(docsDir: string, relativeLibDir: string) : void {
    try {
        new TypeSpecProcessor(docsDir, relativeLibDir).processTypeSpecLibraries();
    } catch (error) {
        console.error(`Error processing typespec library: ${relativeLibDir}`, error);
    }
}

/**
 * Process Alloy framework samples into generated markdown
 */
function processAlloySamples(docsDir: string, relativeSamplesDir: string) : void {
    try {
        new AlloySampleProcessor(docsDir, relativeSamplesDir).processSamples();
    } catch (error) {
        console.error(`Error processing alloy framework samples: ${relativeSamplesDir}`, error);
    }
}
