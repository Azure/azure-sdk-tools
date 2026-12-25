import type { Express } from 'express';
import { IMessageActivity } from '@microsoft/teams.api';
import { App, ExpressAdapter, IActivityContext } from '@microsoft/teams.apps';
import { RAGModel } from '../models/RAGModel.js';
import { logger, teamsSdkLogger } from '../logging/logger.js';
import { getTurnContextLogMeta } from '../logging/utils.js';
import { logMiddleware } from '../middleware/LogMiddleware.js';
import { FeedbackRequestPayload, RAGOptions, sendFeedback, validateBackendEndpoint } from '../backend/rag.js';
import { extractSelectedReasons } from '../cards/components/feedback.js';
import config from '../config/config.js';
import { ConfigFacade } from '../config/configFacade.js';
import { parseConversationId } from '../common/shared.js';
import { ManagedIdentityCredential, TokenCredential } from '@azure/identity';
import { getAccessTokenByManagedIdentity } from '../backend/auth.js';
import { sendActivityWithRetry } from '../activityUtils.js';

export async function createApp(expressApp?: Express): Promise<App> {
  // Initialize all config managers via facade
  await ConfigFacade.initialize();
  const channelConfigManager = ConfigFacade.getChannelConfigManager();
  const tenantConfigManager = ConfigFacade.getTenantConfigManager();

  const credential: TokenCredential = new ManagedIdentityCredential(config.clientId);
  const model = new RAGModel(channelConfigManager, tenantConfigManager, credential);

  const allowUnauthenticated = config.isLocal && !config.clientId;
  const app = new App({
    clientId: allowUnauthenticated ? undefined : config.clientId,
    tenantId: allowUnauthenticated ? undefined : config.tenantId,
    clientSecret: allowUnauthenticated ? undefined : config.clientSecret,
    dangerouslyAllowUnauthenticatedRequests: allowUnauthenticated,
    logger: teamsSdkLogger,
    ...(expressApp ? { httpServerAdapter: new ExpressAdapter(expressApp, { logger: teamsSdkLogger }) } : {}),
  });

  app.use(async (context) => {
    try {
      await logMiddleware(context);
    } catch {
      logger.error('[onTurnError] unhandled error', getTurnContextLogMeta(context));
      await sendActivityWithRetry(context, 'The bot encountered an error or bug.');
      await sendActivityWithRetry(context, 'To continue to run this bot, please fix the bot source code.');
    }
  });

  app.event('error', ({ activity }) => {
    logger.error('[app.error] unhandled error', {
      activityId: activity?.id,
      convId: activity?.conversation?.id,
    });
  });

  app.on('message.submit.feedback', async (context) => {
    logger.info('Received feedback submission', getTurnContextLogMeta(context));
  });

  app.on('message', async (context) => {
    if (context.activity.value?.action) {
      await handleFeedbackSubmit(context, channelConfigManager, credential);
      return;
    }

    await model.handleMessage(context);
  });

  return app;
}

async function handleFeedbackSubmit(
  context: IActivityContext<IMessageActivity>,
  channelConfigManager: ReturnType<typeof ConfigFacade.getChannelConfigManager>,
  credential: TokenCredential
): Promise<void> {
  const { channelId } = parseConversationId(context.activity.conversation.id);
  const ragTenantId = channelConfigManager.getRagTenant(channelId);
  const ragEndpoint = channelConfigManager.getRagEndpoint(channelId);
  validateBackendEndpoint(ragEndpoint);
  const token = await getAccessTokenByManagedIdentity(credential, config.ragScope);
  const ragOptions: RAGOptions = {
    endpoint: ragEndpoint,
    accessToken: token ? token.token : undefined
  };
  const action = context.activity.value?.action;
  const feedbackComment = context.activity.value?.feedbackComment;
  const selectedReasons = extractSelectedReasons(context.activity.value);
  const meta = getTurnContextLogMeta(context);

  const parsed = parseConversationId(context.activity.conversation.id);
  const postLink = parsed.postId ? generateLink(context, parsed.postId) : undefined;

  switch (action) {
    case 'feedback-like': {
      const goodFeedback: FeedbackRequestPayload = {
        channel_id: channelId,
        tenant_id: ragTenantId,
        conversation_id: context.activity.conversation.id,
        conversation_type: 'teams_channel',
        reaction: 'good',
        comment: feedbackComment,
        reasons: selectedReasons,
        link: postLink,
        user_name: context.activity.from?.name,
      };
      await sendFeedback(goodFeedback, ragOptions, meta);
      await sendActivityWithRetry(context, 'Your feedback is received. Thank you!');
      break;
    }
    case 'feedback-dislike': {
      const badFeedback: FeedbackRequestPayload = {
        channel_id: channelId,
        tenant_id: ragTenantId,
        conversation_id: context.activity.conversation.id,
        conversation_type: 'teams_channel',
        reaction: 'bad',
        comment: feedbackComment,
        reasons: selectedReasons,
        link: postLink,
        user_name: context.activity.from?.name,
      };
      await sendFeedback(badFeedback, ragOptions, meta);
      await sendActivityWithRetry(context, 'Your feedback is received. Thank you!');
      break;
    }
    default:
      break;
  }
}

function generateLink(context: IActivityContext<IMessageActivity>, postId: string): string {
  const activity = context.activity;

  const tenantId = activity.conversation?.tenantId;
  const rawConversationId = activity.conversation?.id;
  // Format: 19:xxx@thread.tacv2;messageid=xxx -> 19:xxx@thread.tacv2
  const conversationId = rawConversationId?.split(';')[0] || rawConversationId;

  const channelData = activity.channelData;
  const teamName = channelData?.team?.name || '';
  const channelName = channelData?.channel?.name || '';

  let shareUrl = `https://teams.microsoft.com/l/message/${conversationId}/${postId}`;

  const params = new URLSearchParams();
  if (tenantId) params.append('tenantId', tenantId);
  if (teamName) params.append('teamName', encodeURIComponent(teamName));
  if (channelName) params.append('channelName', encodeURIComponent(channelName));

  const queryString = params.toString();
  if (queryString) {
    shareUrl += `?${queryString}`;
  }

  return shareUrl;
}
