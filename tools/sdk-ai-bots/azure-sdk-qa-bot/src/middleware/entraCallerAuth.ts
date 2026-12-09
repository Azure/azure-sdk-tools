import type { RequestHandler } from 'express';
import type { IToken } from '@microsoft/teams.api';
import type { App } from '@microsoft/teams.apps';
import { logger } from '../logging/logger.js';

const ENTRA_ISSUER_PREFIXES = ['https://login.microsoftonline.com/', 'https://sts.windows.net/'];
const TRUSTED_SERVICE_URL_EXACT_HOSTS = new Set(['smba.trafficmanager.net']);
const TRUSTED_SERVICE_URL_SUFFIXES = [
  '.botframework.com',
  '.botframework.us',
  '.botframework.azure.us',
  '.botframework.azure.cn',
];

function validateTrustedServiceUrl(serviceUrl: unknown): string | null {
  if (typeof serviceUrl !== 'string' || !serviceUrl.trim()) {
    return 'Missing required activity field: serviceUrl';
  }
  let parsed: URL;
  try {
    parsed = new URL(serviceUrl);
  } catch {
    return 'Invalid serviceUrl: must be a valid HTTPS URL';
  }
  if (parsed.protocol !== 'https:') {
    return 'Invalid serviceUrl: must use HTTPS';
  }
  if (parsed.username || parsed.password) {
    return 'Invalid serviceUrl: must not contain embedded credentials';
  }
  if (parsed.port) {
    return 'Invalid serviceUrl: must not specify a custom port';
  }
  const hostname = parsed.hostname.toLowerCase().replace(/\.$/, '');
  const isTrustedHost =
    TRUSTED_SERVICE_URL_EXACT_HOSTS.has(hostname) ||
    TRUSTED_SERVICE_URL_SUFFIXES.some((suffix) => hostname.endsWith(suffix) && hostname.length > suffix.length);
  if (!isTrustedHost) {
    return 'Untrusted serviceUrl host: must be smba.trafficmanager.net or a *.botframework.{com,us,azure.us,azure.cn} host';
  }
  return null;
}

export function isTrustedServiceUrl(serviceUrl: unknown): serviceUrl is string {
  return validateTrustedServiceUrl(serviceUrl) === null;
}

interface DecodedJwtPayload {
  iss?: unknown;
  tid?: unknown;
  azp?: unknown;
  appid?: unknown;
  sub?: unknown;
}

function decodeUnverifiedJwtPayload(rawToken: string): DecodedJwtPayload | null {
  const parts = rawToken.split('.');
  if (parts.length !== 3 || !parts[1]) {
    return null;
  }
  try {
    const json = Buffer.from(parts[1], 'base64url').toString('utf8');
    const parsed = JSON.parse(json);
    return parsed && typeof parsed === 'object' ? (parsed as DecodedJwtPayload) : null;
  } catch {
    return null;
  }
}

function isEntraIssuer(issuer: unknown, loginEndpoint?: string): boolean {
  if (typeof issuer !== 'string') {
    return false;
  }
  const prefixes = loginEndpoint
    ? [`${loginEndpoint.replace(/\/$/, '')}/`, ...ENTRA_ISSUER_PREFIXES]
    : ENTRA_ISSUER_PREFIXES;
  return prefixes.some((prefix) => issuer.startsWith(prefix));
}

function getCallerAppId(payload: DecodedJwtPayload): string | undefined {
  // Entra v2 tokens carry the caller in `azp` and v1 tokens carry it in `appid`.
  // Only consult `appid` when `azp` is absent so a present but disallowed `azp` cannot fall back.
  const caller = 'azp' in payload ? payload.azp : payload.appid;
  return typeof caller === 'string' ? caller.toLowerCase() : undefined;
}

/**
 * Express middleware for POST /api/messages that validates Entra ID tokens from explicitly
 * allowlisted caller apps (such as Logic Apps using the bot's managed identity) using the
 * Teams App's Entra JWT validator. Non-Entra tokens (e.g. Bot Framework Connector) and
 * non-allowlisted Entra callers fall through to Teams SDK's default HttpServer validator.
 */
export function createEntraCallerMiddleware(
  app: Pick<App, 'entraTokenValidator' | 'server' | 'credentials' | 'cloud'>,
  allowedCallerAppIds: readonly string[],
  expectedTenantId?: string
): RequestHandler {
  const allowedCallerSet = new Set(allowedCallerAppIds.map((id) => id.toLowerCase()));
  const normalizedTenantId = expectedTenantId?.toLowerCase();

  return async (req, res, next) => {
    const validator = app.entraTokenValidator;
    if (!validator || allowedCallerSet.size === 0) {
      next();
      return;
    }

    const rawHeader = req.headers.authorization;
    const authHeader = Array.isArray(rawHeader) ? rawHeader[0] : rawHeader;
    if (!authHeader || !authHeader.startsWith('Bearer ')) {
      next();
      return;
    }

    const rawToken = authHeader.slice(7).trim();
    if (!rawToken) {
      next();
      return;
    }

    const unverified = decodeUnverifiedJwtPayload(rawToken);
    if (!unverified || !isEntraIssuer(unverified.iss, app.cloud?.loginEndpoint)) {
      next();
      return;
    }

    const unverifiedCaller = getCallerAppId(unverified);
    if (!unverifiedCaller || !allowedCallerSet.has(unverifiedCaller)) {
      next();
      return;
    }

    let verifiedPayload: DecodedJwtPayload | null;
    try {
      verifiedPayload = await validator.validateAccessToken(rawToken);
    } catch (err) {
      logger.error('Entra caller JWT validation failed', { error: err instanceof Error ? err.message : String(err) });
      res.status(401).json({ error: 'JWT validation failed' });
      return;
    }

    if (!verifiedPayload) {
      res.status(401).json({ error: 'JWT validation failed' });
      return;
    }

    const verifiedCaller = getCallerAppId(verifiedPayload);
    if (!verifiedCaller || !allowedCallerSet.has(verifiedCaller)) {
      logger.error('Entra caller app ID not in allowlist after verification');
      res.status(401).json({ error: 'JWT validation failed' });
      return;
    }

    if (
      normalizedTenantId &&
      (typeof verifiedPayload.tid !== 'string' || verifiedPayload.tid.toLowerCase() !== normalizedTenantId)
    ) {
      logger.error('Entra caller tenant ID mismatch');
      res.status(401).json({ error: 'JWT validation failed' });
      return;
    }

    if (!app.server.onRequest) {
      logger.error('HttpServer.onRequest callback not set');
      res.status(500).json({ error: 'Internal server error' });
      return;
    }

    const serviceUrl = req.body?.serviceUrl;
    const serviceUrlError = validateTrustedServiceUrl(serviceUrl);
    if (serviceUrlError) {
      let safeServiceUrl: string | undefined;
      if (typeof serviceUrl === 'string') {
        try {
          const parsed = new URL(serviceUrl);
          parsed.username = '';
          parsed.password = '';
          safeServiceUrl = parsed.toString();
        } catch {
          safeServiceUrl = serviceUrl;
        }
      }
      logger.error(`Entra caller request rejected: ${serviceUrlError}`, { serviceUrl: safeServiceUrl });
      res.status(403).json({ error: serviceUrlError });
      return;
    }

    const token: IToken = {
      appId: (typeof verifiedPayload.appid === 'string' && verifiedPayload.appid) || app.credentials?.clientId || '',
      from: 'azure',
      fromId: (typeof verifiedPayload.sub === 'string' && verifiedPayload.sub) || '',
      serviceUrl,
      isExpired: () => false,
    };

    try {
      const response = await app.server.onRequest({ body: req.body, token });
      res.status(response.status || 200).send(response.body);
    } catch (err) {
      logger.error('Error processing Entra caller activity', {
        error: err instanceof Error ? err.message : String(err),
      });
      res.status(500).json({ error: 'Internal server error' });
    }
  };
}
