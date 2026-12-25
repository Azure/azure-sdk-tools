import express, { ErrorRequestHandler } from 'express';
import type { IMessageActivity, IMessageActivityInput } from '@microsoft/teams.api';
import { App, ExpressAdapter, type IActivityContext } from '@microsoft/teams.apps';
import { readFileSync } from 'node:fs';
import { connect, type AddressInfo } from 'node:net';
import { gzipSync } from 'node:zlib';
import { describe, it, expect, vi, beforeEach, beforeAll, afterAll } from 'vitest';
import { sendActivityWithRetry, updateActivityWithRetry } from '../src/activityUtils.js';

describe('activityUtils.sendActivityWithRetry', () => {
  let mockContext: Pick<IActivityContext, 'send'>;
  let mockRestError = {
    name: "RestError",
    message: "Too Many Messages",
    statusCode: 429,
    details: { rawBody: "<html>...</html>" },
    response: {
        headers: { "retry-after": "3" },
        status: 429
    },
    stack: "RestError: Bad Request ..."
  };

  it('success send activity', async () => {
    mockContext = {
      send: vi.fn().mockResolvedValue({ id: 'test-resource' }),
    };

    const result = await sendActivityWithRetry(mockContext, "Test activity");
    expect(result).toStrictEqual({ id: 'test-resource' });
  });

  it('429 exception once when send activity', async () => {
    let numOfCalls = 0;
    mockContext = {
      send: vi.fn().mockImplementation(() => {
        if (numOfCalls == 0) {
            numOfCalls++;
            throw mockRestError;
        }
        numOfCalls++;
        return { id: 'test-resource' };
      }),
    };

    const result = await sendActivityWithRetry(mockContext, "Test activity");
    expect(result).toStrictEqual({ id: 'test-resource' });
    expect(numOfCalls).equals(2);
  });

  it('429 exception always when send activity', async () => {
    let numOfCalls = 0;
    mockContext = {
      send: vi.fn().mockImplementation(() => {
        numOfCalls++;
        throw mockRestError;
      }),
    };

    await expect(sendActivityWithRetry(mockContext, "Test activity")).rejects.toThrow("Too Many Messages");
    expect(numOfCalls).equals(6);
  }, 20000);
});

describe('activityUtils.updateActivityWithRetry', () => {
  let mockContext: Pick<IActivityContext, 'api' | 'activity'>;
  let mockRestError = {
    name: "RestError",
    message: "Too Many Messages",
    statusCode: 429,
    details: { rawBody: "<html>...</html>" },
    response: {
        headers: { "retry-after": "3" },
        status: 429
    },
    stack: "RestError: Bad Request ..."
  };

  let updateActivity: IMessageActivityInput & { id: string } = {
    type: 'message',
    id: 'test-resource',
    text: "update message",
  };

  function createUpdateContext(updateFn: ReturnType<typeof vi.fn>): Pick<IActivityContext, 'api' | 'activity'> {
    return {
      activity: {
        conversation: { id: 'test-conversation' },
        id: 'test-activity',
      },
      api: {
        conversations: {
          activities: vi.fn().mockReturnValue({ update: updateFn }),
        },
      },
    } as any;
  }

  it('success update activity', async () => {
    const updateFn = vi.fn().mockResolvedValue({ id: 'test-resource' });
    mockContext = createUpdateContext(updateFn);

    const result = await updateActivityWithRetry(mockContext, updateActivity);
    expect(result).toStrictEqual({ id: 'test-resource' });
    expect(updateFn).toHaveBeenCalledWith('test-resource', updateActivity);
  });

  it('429 exception once when update activity', async () => {
    let numOfCalls = 0;
    const updateFn = vi.fn().mockImplementation(() => {
      if (numOfCalls == 0) {
          numOfCalls++;
          throw mockRestError;
      }
      numOfCalls++;
      return { id: 'test-resource' };
    });
    mockContext = createUpdateContext(updateFn);

    const result = await updateActivityWithRetry(mockContext, updateActivity);
    expect(result).toStrictEqual({ id: 'test-resource' });
    expect(numOfCalls).equals(2);
  });

  it('429 exception always when update activity', async () => {
    let numOfCalls = 0;
    const updateFn = vi.fn().mockImplementation(() => {
      numOfCalls++;
      throw mockRestError;
    });
    mockContext = createUpdateContext(updateFn);

    await expect(updateActivityWithRetry(mockContext, updateActivity)).rejects.toThrow("Too Many Messages");
    expect(numOfCalls).equals(6);
  }, 20000);
});

describe('Teams message HTTP transport', () => {
  let server: ReturnType<express.Express['listen']>;
  let origin: string;
  let endpoint: string;
  const receivedActivity = vi.fn<(activity: IMessageActivity) => void>();

  beforeEach(() => {
    receivedActivity.mockClear();
  });

  beforeAll(async () => {
    const source = readFileSync(new URL('../src/index.ts', import.meta.url), 'utf8');
    const parserRegistration = /expressApp\.use\(express\.json\(\{ limit: '([^']+)' \}\)\);/.exec(source);
    if (!parserRegistration) {
      throw new Error('Expected inline JSON parser registration in src/index.ts');
    }
    const expressApp = express();
    expressApp.use(express.json({ limit: parserRegistration[1] }));
    expressApp.get('/health', (_req, res) => res.status(200).end());
    expressApp.post('/api/messages', (req, res, next) => {
      if (!req.body || typeof req.body !== 'object' || Object.keys(req.body).length === 0) {
        res.status(400).json({ error: 'Activity body is required' });
        return;
      }
      next();
    });
    const teamsApp = new App({
      dangerouslyAllowUnauthenticatedRequests: true,
      httpServerAdapter: new ExpressAdapter(expressApp),
    });
    teamsApp.on('message', async (ctx) => {
      receivedActivity(ctx.activity);
    });
    await teamsApp.initialize();
    const handleError: ErrorRequestHandler = (error, _req, res, _next) => {
      res.status(error.status ?? 500).end();
    };
    expressApp.use(handleError);
    await new Promise<void>((resolve, reject) => {
      server = expressApp.listen(0, '127.0.0.1', (error) => error ? reject(error) : resolve());
    });
    origin = `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
    endpoint = `${origin}/api/messages`;
  });

  afterAll(async () => {
    await new Promise<void>((resolve, reject) => {
      server.close((error) => error ? reject(error) : resolve());
    });
  });

  it('does not accept an empty Logic Apps chunked-upload negotiation as an activity', async () => {
    const response = await fetch(endpoint, {
      method: 'POST',
      headers: {
        'x-ms-transfer-mode': 'chunked',
        'x-ms-content-length': '169000',
      },
    });
    expect(response.status).toBe(400);
    expect(receivedActivity).not.toHaveBeenCalled();
  });

  it('passes a complete text-only JSON activity to Teams SDK processing', async () => {
    const activity = {
      type: 'message',
      id: 'activity-1',
      text: 'Why did CI fail?',
      serviceUrl: 'https://smba.trafficmanager.net/teams/',
      channelId: 'msteams',
      from: { id: 'user-1', name: 'Test User' },
      recipient: { id: 'bot-1', name: 'QA Bot' },
      conversation: { id: 'conv-1' },
    };
    const response = await fetch(endpoint, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(activity),
    });
    expect(response.status).toBe(200);
    expect(receivedActivity).toHaveBeenCalledOnce();
    expect(receivedActivity.mock.calls[0][0].text).toBe('Why did CI fail?');
  });

  it('accepts four maximum-size base64 images', async () => {
    const encoded = 'A'.repeat(4 * Math.ceil(5 * 1024 * 1024 / 3));
    const attachments = Array.from({ length: 4 }, () => ({
      contentType: 'image/*',
      contentUrl: `data:image/png;base64,${encoded}`,
    }));
    const response = await fetch(endpoint, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        type: 'message',
        id: 'activity-img',
        text: '',
        serviceUrl: 'https://smba.trafficmanager.net/teams/',
        channelId: 'msteams',
        from: { id: 'user-1', name: 'Test User' },
        recipient: { id: 'bot-1', name: 'QA Bot' },
        conversation: { id: 'conv-1' },
        attachments,
      }),
    });
    expect(response.status).toBe(200);
    expect(receivedActivity).toHaveBeenCalledOnce();
    const activity = receivedActivity.mock.calls[0][0];
    expect(activity.type).toBe('message');
    expect(activity.attachments).toHaveLength(4);
    expect(activity.attachments!.map((attachment) => attachment.contentUrl!.length)).toEqual(
      attachments.map((attachment) => attachment.contentUrl.length),
    );
  }, 10000);

  it('rejects request bodies beyond the transport limit', async () => {
    const response = await fetch(endpoint, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ text: 'A'.repeat(30 * 1024 * 1024) }),
    });
    expect(response.status).toBe(413);
    expect(receivedActivity).not.toHaveBeenCalled();
  }, 10000);

  it('stays available after rejecting a gzip body with trailing bytes', async () => {
    const body = Buffer.concat([
      gzipSync(Buffer.from('{}')),
      Buffer.from([0x00]),
      Buffer.alloc(100 * 1024, 0x58),
    ]);
    const port = (server.address() as AddressInfo).port;
    // A raw socket preserves the trailing bytes from the reported exploit.
    const head = [
      'POST /api/messages HTTP/1.1',
      `Host: 127.0.0.1:${port}`,
      'Content-Type: application/json',
      'Content-Encoding: gzip',
      `Content-Length: ${body.length}`,
      'Connection: close',
      '',
      '',
    ].join('\r\n');
    await new Promise<void>((resolve, reject) => {
      const socket = connect(port, '127.0.0.1', () => {
        socket.end(Buffer.concat([Buffer.from(head), body]));
      });
      socket.resume();
      socket.on('end', resolve);
      socket.on('error', reject);
    });

    // The vulnerable decoder emits its unhandled error after the response completes.
    await new Promise((resolve) => setTimeout(resolve, 200));
    expect((await fetch(`${origin}/health`)).status).toBe(200);
  });
});
