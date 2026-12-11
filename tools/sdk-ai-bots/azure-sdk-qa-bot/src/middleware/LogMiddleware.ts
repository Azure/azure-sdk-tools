import type { IActivityContext } from '@microsoft/teams.apps';
import { logger } from '../logging/logger.js';
import { getTurnContextLogMeta } from '../logging/utils.js';

export async function logMiddleware(context: IActivityContext): Promise<void> {
  const { activity } = context;
  const meta = getTurnContextLogMeta(context);
  logger.info('Incoming activity', { meta });

  await context.next();

  logger.info('Turn processing completed', { convId: activity.conversation.id, meta });
}
