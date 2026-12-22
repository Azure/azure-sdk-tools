import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import axios from 'axios';
import { createApp } from '../src/app/app.js';
import { logger } from '../src/logging/logger.js';

const handlers: Record<string, (context: any) => Promise<void>> = {};
vi.mock('@microsoft/teams.apps', () => ({
  App: class {
    use(handler) { handlers.turn = handler; }
    event(name, handler) { handlers[name] = handler; }
    on(name, handler) { handlers[name] = handler; }
  },
}));
vi.mock('../src/config/config.js', () => ({
  default: { allowedBackendHosts: ['backend.example'] },
  ragApiPaths: { completion: '/completion', feedback: '/feedback' },
}));
vi.mock('../src/config/configFacade.js', () => ({
  ConfigFacade: {
    initialize: vi.fn(),
    getChannelConfigManager: () => ({
      getChannelConfig: () => ({ tenant: 'general', endpoint: 'https://backend.example' }),
      getRagTenant: () => 'general',
      getRagEndpoint: () => 'https://backend.example',
    }),
    getTenantConfigManager: () => ({}),
  },
}));
vi.mock('../src/backend/auth.js', () => ({ getAccessTokenByManagedIdentity: vi.fn() }));
vi.mock('axios', () => ({
  default: {
    post: vi.fn(),
    isAxiosError: () => false,
  },
}));

const activity = {
  id: 'activity', type: 'message', text: 'private-question',
  conversation: { id: 'thread' }, from: { id: 'private-id', name: 'private-name' },
  recipient: { id: 'bot' },
};

function expectMetadataOnly() {
  const calls = [logger.info, logger.warn, logger.error].flatMap((log) => vi.mocked(log).mock.calls);
  expect(JSON.stringify(calls)).not.toContain('private');
}

describe('Teams turn privacy', () => {
  beforeEach(async () => {
    vi.clearAllMocks();
    vi.spyOn(logger, 'info').mockReturnThis();
    vi.spyOn(logger, 'warn').mockReturnThis();
    vi.spyOn(logger, 'error').mockReturnThis();
    await createApp();
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('keeps current runtime identity and image context without logging or persisting them', async () => {
    vi.mocked(axios.post).mockResolvedValueOnce({
      status: 200, data: { id: 'reply', answer: 'private-answer', has_result: true },
    });
    const image = 'https://example.org/private-current.png';
    await handlers.message({
      activity: { ...activity, attachments: [{ contentType: 'image/png', contentUrl: image }] },
      send: vi.fn().mockResolvedValue({ id: 'reply' }),
    });
    expect(axios.post).toHaveBeenCalledWith('https://backend.example/completion', expect.objectContaining({
      message: { role: 'user', content: activity.text, user_id: activity.from.id, user_name: activity.from.name },
      additional_infos: [
        expect.objectContaining({ link: image }),
      ],
    }), expect.anything());
    expectMetadataOnly();
  });

  it.each(['feedback-like', 'feedback-dislike'])('forwards %s without logging the sender or feedback', async (action) => {
    vi.mocked(axios.post).mockRejectedValueOnce({ body: 'private-backend-error' });
    const value = { action, feedbackComment: 'private-comment', reasons: ['private-reason'], reason_0: 'true' };
    const context = { activity: { ...activity, value }, send: vi.fn() };
    await handlers['message.submit.feedback'](context);
    await handlers.message(context);
    const payload = vi.mocked(axios.post).mock.calls[0][1];
    expect(payload).toMatchObject({ comment: value.feedbackComment, reasons: value.reasons });
    expect(payload).toHaveProperty('user_name', activity.from.name);
    expectMetadataOnly();
  });

  it('does not log error messages or stacks from failed turns', async () => {
    const error = new Error('private-error');
    await handlers.turn({ activity, next: vi.fn().mockRejectedValue(error), send: vi.fn() });
    await handlers.error({ activity, error });
    expect(logger.error).toHaveBeenCalledTimes(2);
    expectMetadataOnly();
  });
});
