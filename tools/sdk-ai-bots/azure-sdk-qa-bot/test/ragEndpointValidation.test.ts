import { describe, it, expect, vi, beforeEach } from 'vitest';
import axios from 'axios';
import {
  CompletionRequestPayload,
  FeedbackRequestPayload,
  getRAGReply,
  sendFeedback,
  validateBackendEndpoint,
} from '../src/backend/rag.js';
import { RAGModel } from '../src/models/RAGModel.js';
import { getAccessTokenByManagedIdentity } from '../src/backend/auth.js';

const mockConfig = vi.hoisted(() => ({
  isLocal: false,
  ragScope: 'api://azure-sdk-qa-bot/.default',
  allowedBackendHosts: ['approved-backend.azurewebsites.net'],
}));

vi.mock('../src/config/config.js', () => ({
  default: mockConfig,
  ragApiPaths: {
    completion: '/completion',
    feedback: '/feedback',
  },
}));

vi.mock('../src/logging/logger.js', () => ({
  logger: {
    info: vi.fn(),
    warn: vi.fn(),
    error: vi.fn(),
    debug: vi.fn(),
  },
}));

vi.mock('../src/backend/auth.js', () => ({
  getAccessTokenByManagedIdentity: vi.fn(async () => ({ token: 'msi-secret-token', expiresOnTimestamp: Date.now() + 3600_000 })),
}));

vi.mock('axios', () => ({
  default: {
    post: vi.fn(),
    isAxiosError: vi.fn((err: any) => Boolean(err?.isAxiosError)),
  },
}));

describe('validateBackendEndpoint', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    mockConfig.isLocal = false;
    mockConfig.allowedBackendHosts = ['approved-backend.azurewebsites.net'];
  });

  it('accepts an approved https:// endpoint and normalizes host casing', () => {
    const parsed = validateBackendEndpoint('https://Approved-Backend.AzureWebsites.net/custom');
    expect(parsed.origin).toBe('https://approved-backend.azurewebsites.net');
  });

  it('rejects non-https schemes in non-local mode', () => {
    expect(() => validateBackendEndpoint('http://approved-backend.azurewebsites.net')).toThrow(/https:\/\//);
    expect(() => validateBackendEndpoint('file:///etc/passwd')).toThrow(/https:\/\//);
    expect(() => validateBackendEndpoint('ftp://approved-backend.azurewebsites.net')).toThrow(/https:\/\//);
  });

  it('rejects malformed URLs and embedded credentials', () => {
    expect(() => validateBackendEndpoint('not-a-url')).toThrow(/Invalid backend endpoint URL/);
    expect(() => validateBackendEndpoint('https://user:pass@approved-backend.azurewebsites.net')).toThrow(
      /embedded credentials/
    );
  });

  it('rejects non-allowlisted hosts and empty allowlists (fail closed)', () => {
    expect(() => validateBackendEndpoint('https://evil.attacker.com')).toThrow(/not in the allowed backend hosts list/);
    expect(() => validateBackendEndpoint('https://approved-backend.azurewebsites.net.evil.com')).toThrow(
      /not in the allowed backend hosts list/
    );

    mockConfig.allowedBackendHosts = [];
    expect(() => validateBackendEndpoint('https://approved-backend.azurewebsites.net')).toThrow(
      /not in the allowed backend hosts list/
    );
  });

  it('allows http://localhost and http://[::1] only when isLocal is true', () => {
    expect(() => validateBackendEndpoint('http://localhost:8080')).toThrow(/https:\/\//);

    mockConfig.isLocal = true;
    expect(validateBackendEndpoint('http://localhost:8080').origin).toBe('http://localhost:8080');
    expect(validateBackendEndpoint('http://[::1]:8080').origin).toBe('http://[::1]:8080');
  });
});

describe('rag.ts endpoint validation and redirect handling', () => {
  const completionPayload: CompletionRequestPayload = {
    tenant_id: 'general',
    message: { role: 'user', content: 'hello' },
  };
  const feedbackPayload: FeedbackRequestPayload = {
    tenant_id: 'general',
    reaction: 'good',
  };

  beforeEach(() => {
    vi.clearAllMocks();
    mockConfig.isLocal = false;
    mockConfig.allowedBackendHosts = ['approved-backend.azurewebsites.net'];
  });

  it('fails closed in getRAGReply and sendFeedback without calling axios.post for unapproved endpoints', async () => {
    await expect(
      getRAGReply(completionPayload, { endpoint: 'https://evil.attacker.com', accessToken: 'msi-secret-token' }, {})
    ).rejects.toThrow(/not in the allowed backend hosts list/);

    await expect(
      sendFeedback(feedbackPayload, { endpoint: 'http://approved-backend.azurewebsites.net', accessToken: 'msi-secret-token' }, {})
    ).rejects.toThrow(/https:\/\//);

    expect(axios.post).not.toHaveBeenCalled();
  });

  it('disables redirects (maxRedirects: 0) when calling axios.post on approved endpoints', async () => {
    vi.mocked(axios.post).mockResolvedValueOnce({
      status: 200,
      data: { id: '1', answer: 'ok', has_result: true },
    } as any);

    await getRAGReply(
      completionPayload,
      { endpoint: 'https://approved-backend.azurewebsites.net/ignored-path', accessToken: 'msi-secret-token' },
      {}
    );

    expect(axios.post).toHaveBeenCalledWith(
      'https://approved-backend.azurewebsites.net/completion',
      completionPayload,
      expect.objectContaining({
        maxRedirects: 0,
        headers: expect.objectContaining({
          Authorization: 'Bearer msi-secret-token',
        }),
      })
    );

    vi.mocked(axios.post).mockResolvedValueOnce({ status: 200, data: {} } as any);
    await sendFeedback(
      feedbackPayload,
      { endpoint: 'https://approved-backend.azurewebsites.net', accessToken: 'msi-secret-token' },
      {}
    );

    expect(axios.post).toHaveBeenLastCalledWith(
      'https://approved-backend.azurewebsites.net/feedback',
      feedbackPayload,
      expect.objectContaining({
        maxRedirects: 0,
      })
    );
  });

  it('returns undefined when axios rejects a redirect (maxRedirects: 0)', async () => {
    vi.mocked(axios.post).mockRejectedValueOnce({
      isAxiosError: true,
      name: 'AxiosError',
      message: 'Maximum number of redirects exceeded',
      response: { status: 302 },
    });

    const result = await getRAGReply(
      completionPayload,
      { endpoint: 'https://approved-backend.azurewebsites.net', accessToken: 'msi-secret-token' },
      {}
    );

    expect(result).toBeUndefined();
  });
});

describe('RAGModel token acquisition guard', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    mockConfig.isLocal = false;
    mockConfig.allowedBackendHosts = ['approved-backend.azurewebsites.net'];
  });

  it('does not acquire MSI token when channel endpoint is unapproved', async () => {
    const channelConfigManager = {
      getChannelConfig: vi.fn(() => ({
        id: 'channel-1',
        name: 'test-channel',
        tenant: 'general',
        endpoint: 'https://evil.attacker.com',
      })),
    } as any;

    const model = new RAGModel({} as any, channelConfigManager, {} as any, {} as any);
    const context = {
      activity: {
        id: 'act-1',
        channelId: 'msteams',
        from: { id: 'user-1', name: 'Test User' },
        conversation: { id: '19:channel-1@thread.tacv2' },
        channelData: {},
      },
    } as any;

    await expect(
      model.completePrompt(context, {} as any, {} as any, {} as any, {} as any)
    ).rejects.toThrow(/not in the allowed backend hosts list/);

    expect(getAccessTokenByManagedIdentity).not.toHaveBeenCalled();
    expect(axios.post).not.toHaveBeenCalled();
  });
});
