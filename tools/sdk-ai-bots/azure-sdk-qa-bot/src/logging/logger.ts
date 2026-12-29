import winston from 'winston';

export const logger = winston.createLogger({
  // TODO: add env vars for log level
  level: process.env.LOG_LEVEL || 'info',

  format: winston.format.combine(
    winston.format.json(),
    winston.format.timestamp(),
    winston.format.errors({ stack: true }),
    winston.format.splat()
  ),
  defaultMeta: { service: 'azure-sdk-qa-teams-bot' },
  transports: [
    new winston.transports.Console({
      level: 'info',
      stderrLevels: [],
    }),

    new winston.transports.Console({
      level: 'error',
      stderrLevels: ['warn', 'error'],
      consoleWarnLevels: ['warn'],
    }),
  ],
});

// SDK diagnostics can include entire activities and HTTP errors, even at error level.
export const teamsSdkLogger = {
  child() { return this; },
  trace() {},
  debug() {},
  info() {},
  warn() { logger.warn('Teams SDK warning'); },
  error() { logger.error('Teams SDK error'); },
  log(level: string) {
    if (level === 'error' || level === 'warn') this[level]();
  },
};
