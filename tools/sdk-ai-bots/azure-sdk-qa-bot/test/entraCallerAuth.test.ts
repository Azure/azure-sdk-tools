import { describe, it, expect, vi, beforeEach } from 'vitest';
import { createEntraCallerMiddleware, isTrustedServiceUrl } from '../src/middleware/entraCallerAuth.js';

function makeFakeJwt(payload: Record<string, unknown>): string {
  const header = Buffer.from(JSON.stringify({ alg: 'RS256', typ: 'JWT' })).toString('base64url');
  const body = Buffer.from(JSON.stringify(payload)).toString('base64url');
  return `${header}.${body}.signature`;
}

function makeMockRes() {
  const res = {
    statusCode: 200,
    sentBody: undefined as unknown,
    status: vi.fn((code: number) => {
      res.statusCode = code;
      return res;
    }),
    json: vi.fn((body: unknown) => {
      res.sentBody = body;
      return res;
    }),
    send: vi.fn((body: unknown) => {
      res.sentBody = body;
      return res;
    }),
  };
  return res;
}

describe('createEntraCallerMiddleware', () => {
  const clientId = '5f27e2e7-84d6-4e3c-b7d0-43cde3b9b89c';
  const tenantId = '72f988bf-86f1-41af-91ab-2d7cd011db47';

  let validateAccessToken: ReturnType<typeof vi.fn>;
  let onRequest: ReturnType<typeof vi.fn>;
  let mockApp: any;

  beforeEach(() => {
    validateAccessToken = vi.fn();
    onRequest = vi.fn(async () => ({ status: 200, body: { ok: true } }));
    mockApp = {
      entraTokenValidator: { validateAccessToken },
      server: { onRequest },
      credentials: { clientId: clientId, tenantId },
      cloud: { loginEndpoint: 'https://login.microsoftonline.com' },
    };
  });

  it('passes Bot Framework Connector tokens through to next()', async () => {
    const token = makeFakeJwt({
      iss: 'https://api.botframework.com',
      aud: clientId,
      appid: clientId,
    });
    const middleware = createEntraCallerMiddleware(mockApp, [clientId], tenantId);
    const req = { headers: { authorization: `Bearer ${token}` }, body: { type: 'message' } } as any;
    const res = makeMockRes();
    const next = vi.fn();

    await middleware(req, res as any, next);

    expect(next).toHaveBeenCalledOnce();
    expect(validateAccessToken).not.toHaveBeenCalled();
    expect(onRequest).not.toHaveBeenCalled();
  });

  it('passes non-allowlisted Entra callers (e.g. Agent 365) through to next()', async () => {
    const token = makeFakeJwt({
      iss: `https://sts.windows.net/${tenantId}/`,
      tid: tenantId,
      appid: '5a807f24-c9de-44ee-a3a7-329e88a00ffc',
    });
    const middleware = createEntraCallerMiddleware(mockApp, [clientId], tenantId);
    const req = { headers: { authorization: `Bearer ${token}` }, body: { type: 'message' } } as any;
    const res = makeMockRes();
    const next = vi.fn();

    await middleware(req, res as any, next);

    expect(next).toHaveBeenCalledOnce();
    expect(validateAccessToken).not.toHaveBeenCalled();
  });

  it('validates and dispatches allowlisted Entra caller tokens (Logic App MSI)', async () => {
    const verifiedPayload = {
      iss: `https://sts.windows.net/${tenantId}/`,
      tid: tenantId,
      appid: clientId,
      sub: 'principal-obj-id',
    };
    const token = makeFakeJwt(verifiedPayload);
    validateAccessToken.mockResolvedValue(verifiedPayload);

    const middleware = createEntraCallerMiddleware(mockApp, [clientId], tenantId);
    const activity = { type: 'message', text: 'hello', serviceUrl: 'https://smba.trafficmanager.net/amer/' };
    const req = { headers: { authorization: `Bearer ${token}` }, body: activity } as any;
    const res = makeMockRes();
    const next = vi.fn();

    await middleware(req, res as any, next);

    expect(next).not.toHaveBeenCalled();
    expect(validateAccessToken).toHaveBeenCalledWith(token);
    expect(onRequest).toHaveBeenCalledWith({
      body: activity,
      token: expect.objectContaining({
        appId: clientId,
        from: 'azure',
        fromId: 'principal-obj-id',
        serviceUrl: 'https://smba.trafficmanager.net/amer/',
      }),
    });
    expect(res.status).toHaveBeenCalledWith(200);
    expect(res.send).toHaveBeenCalledWith({ ok: true });
  });

  it('returns 401 when Entra JWT cryptographic validation fails', async () => {
    const token = makeFakeJwt({
      iss: `https://sts.windows.net/${tenantId}/`,
      tid: tenantId,
      appid: clientId,
    });
    validateAccessToken.mockResolvedValue(null);

    const middleware = createEntraCallerMiddleware(mockApp, [clientId], tenantId);
    const req = { headers: { authorization: `Bearer ${token}` }, body: { type: 'message' } } as any;
    const res = makeMockRes();
    const next = vi.fn();

    await middleware(req, res as any, next);

    expect(next).not.toHaveBeenCalled();
    expect(onRequest).not.toHaveBeenCalled();
    expect(res.status).toHaveBeenCalledWith(401);
  });

  it('returns 401 when verified token tenant ID does not match expected tenant', async () => {
    const token = makeFakeJwt({
      iss: `https://sts.windows.net/other-tenant/`,
      tid: 'other-tenant',
      appid: clientId,
    });
    validateAccessToken.mockResolvedValue({
      iss: `https://sts.windows.net/other-tenant/`,
      tid: 'other-tenant',
      appid: clientId,
    });

    const middleware = createEntraCallerMiddleware(mockApp, [clientId], tenantId);
    const req = { headers: { authorization: `Bearer ${token}` }, body: { type: 'message' } } as any;
    const res = makeMockRes();
    const next = vi.fn();

    await middleware(req, res as any, next);

    expect(next).not.toHaveBeenCalled();
    expect(onRequest).not.toHaveBeenCalled();
    expect(res.status).toHaveBeenCalledWith(401);
  });

  it('does not fall back to appid when azp is present and disallowed', async () => {
    const token = makeFakeJwt({
      iss: `https://login.microsoftonline.com/${tenantId}/v2.0`,
      tid: tenantId,
      azp: '00000000-0000-0000-0000-000000000000',
      appid: clientId,
    });

    const middleware = createEntraCallerMiddleware(mockApp, [clientId], tenantId);
    const req = { headers: { authorization: `Bearer ${token}` }, body: { type: 'message' } } as any;
    const res = makeMockRes();
    const next = vi.fn();

    await middleware(req, res as any, next);

    expect(next).toHaveBeenCalledOnce();
    expect(validateAccessToken).not.toHaveBeenCalled();
  });

  it.each([
    ['untrusted host', 'https://attacker.example/v3/conversations', 'Untrusted serviceUrl host'],
    ['spoofed subdomain', 'https://smba.trafficmanager.net.attacker.example/amer/', 'Untrusted serviceUrl host'],
    ['non-https scheme', 'http://smba.trafficmanager.net/amer/', 'must use HTTPS'],
    ['custom port', 'https://smba.trafficmanager.net:8443/amer/', 'must not specify a custom port'],
    ['missing serviceUrl', undefined, 'Missing required activity field: serviceUrl'],
  ])('returns 403 and does not dispatch when serviceUrl is invalid (%s)', async (_label, serviceUrl, expectedMessage) => {
    const verifiedPayload = {
      iss: `https://sts.windows.net/${tenantId}/`,
      tid: tenantId,
      appid: clientId,
      sub: 'principal-obj-id',
    };
    const token = makeFakeJwt(verifiedPayload);
    validateAccessToken.mockResolvedValue(verifiedPayload);

    const middleware = createEntraCallerMiddleware(mockApp, [clientId], tenantId);
    const req = {
      headers: { authorization: `Bearer ${token}` },
      body: { type: 'message', text: 'hello', serviceUrl },
    } as any;
    const res = makeMockRes();
    const next = vi.fn();

    await middleware(req, res as any, next);

    expect(next).not.toHaveBeenCalled();
    expect(onRequest).not.toHaveBeenCalled();
    expect(res.status).toHaveBeenCalledWith(403);
    expect(res.json).toHaveBeenCalledWith({
      error: expect.stringContaining(expectedMessage),
    });
  });
});

describe('isTrustedServiceUrl', () => {
  it('accepts trusted HTTPS Connector origins', () => {
    expect(isTrustedServiceUrl('https://smba.trafficmanager.net/amer/')).toBe(true);
    expect(isTrustedServiceUrl('https://smba.trafficmanager.net/apac/72f988bf-86f1-41af-91ab-2d7cd011db47')).toBe(true);
    expect(isTrustedServiceUrl('https://api.botframework.com/')).toBe(true);
  });

  it('rejects untrusted, malformed, or non-HTTPS origins', () => {
    expect(isTrustedServiceUrl('https://evil-botframework.com/')).toBe(false);
    expect(isTrustedServiceUrl('https://user:pass@smba.trafficmanager.net/amer/')).toBe(false);
    expect(isTrustedServiceUrl('http://api.botframework.com/')).toBe(false);
    expect(isTrustedServiceUrl('not-a-url')).toBe(false);
    expect(isTrustedServiceUrl('')).toBe(false);
  });
});
