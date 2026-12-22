import { IMessageActivity } from '@microsoft/teams.api';
import { IActivityContext } from '@microsoft/teams.apps';
import { AdditionalInfo, CompletionRequestPayload, getRAGReply, Message, RAGOptions, validateBackendEndpoint } from '../backend/rag.js';
import { ReplyHandler } from '../turn/ReplyHandler.js';
import config from '../config/config.js';
import { MessageWithRemoteContent, PromptGenerator } from '../input/PromptGenerator.js';
import { logger } from '../logging/logger.js';
import { getTurnContextLogMeta } from '../logging/utils.js';
import { ChannelConfigManager } from '../config/channel.js';
import { TenantConfigManager } from '../config/tenant.js';
import { ConversationHandler, ConversationMessage, Prompt } from '../input/ConversationHandler.js';
import { parseConversationId } from '../common/shared.js';
import { TokenCredential } from '@azure/identity';
import { getAccessTokenByManagedIdentity } from '../backend/auth.js';

export class RAGModel {
  private readonly conversationHandler: ConversationHandler;
  private readonly promptGenerator = new PromptGenerator();
  private readonly channelConfigManager: ChannelConfigManager;
  private readonly tenantConfigManager: TenantConfigManager;
  private readonly credential: TokenCredential;

  constructor(
    conversationHandler: ConversationHandler,
    channelConfigManager: ChannelConfigManager,
    tenantConfigManager: TenantConfigManager,
    credential: TokenCredential,
  ) {
    this.conversationHandler = conversationHandler;
    this.channelConfigManager = channelConfigManager;
    this.tenantConfigManager = tenantConfigManager;
    this.credential = credential;
  }

  public async handleMessage(context: IActivityContext<IMessageActivity>): Promise<void> {
    const meta = getTurnContextLogMeta(context);
    const { channelId } = parseConversationId(context.activity.conversation.id);
    const channelConfig = this.channelConfigManager.getChannelConfig(channelId);
    const ragTenantId = channelConfig.tenant;
    const ragEndpoint = channelConfig.endpoint;
    // Validate endpoint scheme and host allowlist before acquiring the MSI bearer token.
    validateBackendEndpoint(ragEndpoint);
    const token = await getAccessTokenByManagedIdentity(this.credential, config.ragScope);
    const channelName =
      channelConfig.name && channelConfig.name !== 'default'
        ? channelConfig.name
        : context.activity.channelData?.channel?.name;
    logger.info(`Processing request for channel ${channelId} (${channelName ?? 'default'}) on rag tenant: ${ragTenantId}, endpoint: ${ragEndpoint}`, { meta });
    const ragOptions: RAGOptions = {
      endpoint: ragEndpoint,
      accessToken: token ? token.token : undefined
    };
    logger.info('Received activity', {
      activityId: context.activity.id,
      attachmentCount: context.activity.attachments?.length ?? 0,
      meta,
    });

    const replyHandler = new ReplyHandler(context, this.conversationHandler, this.tenantConfigManager);

    const conversationId = context.activity.conversation.id;
    const conversationMessages = await this.conversationHandler.getConversationMessages(conversationId, meta);

    const replyStartTimestamp = new Date();

    const currentPrompt = this.promptGenerator.generateCurrentPrompt(context, meta);
    const fullPrompt = await this.generateFullPrompt(currentPrompt, conversationMessages, meta);
    const completionPayload = this.convertFullPromptToCompletionRequestPayload(
      fullPrompt,
      ragTenantId,
      channelName,
      this.isDirectBotMention(context.activity),
      context.activity.id
    );

    logger.info('prompt to RAG', {
      prompt: { ...fullPrompt, additionalInfo: { imageCount: fullPrompt.additionalInfo.images.length } },
      meta,
    });
    let ragReply = await getRAGReply(completionPayload, ragOptions, meta);
    if (!ragReply) {
      ragReply = {
        id: 'N/A',
        answer: '⚠️Unable to establish a connection to the AI service at this time. Please try again later.',
        has_result: false,
        references: undefined,
      };
    }
    await replyHandler.sendReply(replyStartTimestamp, ragReply, currentPrompt, conversationMessages, ragTenantId);
  }

  private convertFullPromptToCompletionRequestPayload(
    fullPrompt: MessageWithRemoteContent,
    tenantId: string,
    channelName?: string,
    isDirectMention = false,
    messageId?: string
  ): CompletionRequestPayload {
    const message: Message = {
      ...(messageId ? { id: messageId } : {}),
      role: 'user',
      content: fullPrompt.currentQuestion,
      user_name: fullPrompt.userName,
      user_id: fullPrompt.userID,
    };

    const additional_infos: AdditionalInfo[] = [];
    fullPrompt.additionalInfo.images.forEach((image) => {
      additional_infos.push({ type: 'image', content: image.text, link: image.url.toString() });
    });

    const payload: CompletionRequestPayload = {
      tenant_id: tenantId,
      ...(channelName ? { channel_name: channelName } : {}),
      message: message,
      additional_infos,
      conversation_id: fullPrompt.conversationID,
      conversation_type: 'teams_channel',
      is_direct_mention: isDirectMention,
    };

    return payload;
  }

  private isDirectBotMention(activity: IMessageActivity): boolean {
    const recipientId = activity.recipient?.id;
    if (!recipientId) {
      return false;
    }
    return (activity.entities ?? []).some(
      (entity) => entity.type === 'mention' && entity.mentioned?.id === recipientId
    );
  }

  private async generateFullPrompt(
    prompt: Prompt,
    messages: ConversationMessage[],
    meta: object
  ): Promise<MessageWithRemoteContent> {
    logger.info(`Add conversation messages to prompt`, { meta, messages: messages });
    const fullPrompt = await this.promptGenerator.generateFullPrompt(prompt, messages, meta);
    return fullPrompt;
  }
}
