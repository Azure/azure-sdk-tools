// Import required packages
import express from 'express';

// This bot's main application.
import { createApp } from './app/app.js';
import config from './config/config.js';
import { logger } from './logging/logger.js';
import { createEntraCallerMiddleware } from './middleware/entraCallerAuth.js';

// Create express application.
const expressApp = express();
// The app allows 4 images at 5 MiB each; base64 needs ~27 MiB, plus activity metadata.
// Registered before app.initialize() so ExpressAdapter's default express.json() (100kb) skips re-parsing.
expressApp.use(express.json({ limit: '30mb' }));

// Reject non-JSON / empty-body requests on /api/messages (e.g., Logic Apps chunked-upload negotiation)
expressApp.post('/api/messages', (req, res, next) => {
  if (!req.body || typeof req.body !== 'object' || Object.keys(req.body).length === 0) {
    res.status(400).json({ error: 'Activity body is required' });
    return;
  }
  next();
});

// Health check endpoint
expressApp.get('/health', (req, res) => {
  try {
    // Perform basic health checks
    const healthStatus = {
      status: 'healthy',
      timestamp: new Date().toISOString(),
      uptime: process.uptime(),
      version: '1.0.0',
    };

    logger.info('Health check requested');

    res.status(200).json(healthStatus);
  } catch {
    logger.error('Health check failed');
    res.status(503).json({
      status: 'unhealthy',
      timestamp: new Date().toISOString(),
      error: 'Internal server error',
    });
  }
});

const app = await createApp(expressApp);
// Registered before app.initialize() so allowlisted Entra callers (e.g. Logic App managed identity)
// are validated before ExpressAdapter's default /api/messages handler.
expressApp.post(
  '/api/messages',
  createEntraCallerMiddleware(app, config.allowedEntraCallerAppIds, config.tenantId)
);
await app.initialize();

// Express's default error handler logs stack traces that can include malformed request bodies.
const requestErrorHandler: express.ErrorRequestHandler = (error, _req, res, _next) => {
  const status = Number.isInteger(error?.status) && error.status >= 400 && error.status < 600 ? error.status : 500;
  logger.error('Request failed', { status });
  if (res.headersSent) {
    res.end();
    return;
  }
  res.sendStatus(status);
};
expressApp.use(requestErrorHandler);

const server = expressApp.listen(process.env.port || process.env.PORT || 3978, () => {
  const address = server.address();
  if (!address) {
    logger.error('Server address is not defined');
    return;
  }
  const port = typeof address === 'string' ? address : address.port;
  logger.info(`\nBot Started, ${expressApp.name} listening to ${port}`);
});
