import { IMessageActivity, MessageActivityInput } from '@microsoft/teams.api';
import { IActivityContext } from '@microsoft/teams.apps';
import { getTurnContextLogMeta } from '../logging/utils.js';
import { createContactCard } from '../cards/components/contact.js';
import { TenantConfigManager, KnownTenants } from '../config/tenant.js';
import {
  CompletionResponsePayload,
  isCompletionResponsePayload,
  RagApiError,
} from '../backend/rag.js';
import { logger } from '../logging/logger.js';
import { sendActivityWithRetry } from '../activityUtils.js';
import { getTeamsMentionEntities } from '../common/mentions.js';

export type ReplyContext = Pick<IActivityContext<IMessageActivity>, 'activity' | 'send'>;

export class ReplyHandler {
  private readonly context: ReplyContext;
  private readonly tenantConfigManager: TenantConfigManager;
  private meta: object;

  constructor(
    context: ReplyContext,
    tenantConfigManager: TenantConfigManager
  ) {
    this.context = context;
    this.meta = getTurnContextLogMeta(context);
    this.tenantConfigManager = tenantConfigManager;
  }

  public async sendReply(reply: CompletionResponsePayload | RagApiError, currentChannelTenant?: string) {
    if (isCompletionResponsePayload(reply) && reply.is_first_reply === true) {
      await this.sendContactCard();
    }
    const { answer, isError } = this.generateAnswer(reply);
    const routeTenant = isCompletionResponsePayload(reply) ? reply.route_tenant : undefined;
    const routeChannelName = isCompletionResponsePayload(reply) ? reply.route_channel_name : undefined;
    const routeChannelLink = isCompletionResponsePayload(reply) ? reply.route_channel_link : undefined;
    const traceId = isCompletionResponsePayload(reply) ? reply.trace_id : undefined;
    const formattedAnswer = await this.formatAnswer(
      answer,
      isError,
      routeTenant,
      currentChannelTenant,
      routeChannelName,
      routeChannelLink
    );
    const mentions = getTeamsMentionEntities(
      answer,
      isCompletionResponsePayload(reply) ? reply.mentions : undefined
    );
    const activity = new MessageActivityInput(formattedAnswer).addAiGenerated();
    if (traceId) {
      activity.addSensitivityLabel({
        '@id': '',
        '@type': 'CreativeWork',
        name: 'Internal Tracking',
        description: `Trace ID: ${traceId}`,
      });
    }
    if (mentions.length > 0) {
      activity.addEntities(...mentions);
    }

    await sendActivityWithRetry(this.context, activity);
  }

  private generateAnswer(reply: CompletionResponsePayload | RagApiError): { answer: string; isError: boolean } {
    if (!isCompletionResponsePayload(reply)) {
      const shouldRetryLater = reply.code === 'LLM_SERVICE_FAILURE' || reply.code === 'SEARCH_FAILURE';
      const retryMessage = shouldRetryLater ? ' Please try again later.' : '';
      const errorReply = `🚫Sorry, I'm having some ${reply.category} issues right now and can't answer your question.${retryMessage} Error: ${reply.message}.`;
      return { answer: errorReply, isError: true };
    }

    // received reply successfully
    const answerWithReferences = this.addReferencesToReply(reply);
    return { answer: answerWithReferences, isError: false };
  }

  /**
   * Format the answer with conditional footer based on route_channel / route_tenant.
   * For error responses, returns the answer as-is without footer.
   */
  private async formatAnswer(
    answer: string,
    isError: boolean,
    routeTenant?: string,
    currentChannelTenant?: string,
    routeChannelName?: string,
    routeChannelLink?: string
  ): Promise<string> {
    // For error responses, return plain text without footer
    if (isError) {
      return answer;
    }

    const footerParts: string[] = [];

    if (routeChannelName) {
      const channelLink = routeChannelLink ? `[${routeChannelName}](${routeChannelLink})` : `${routeChannelName}`;
      footerParts.push(`💬 Not resolved? Please re-post in the 👉 ${channelLink} channel where our domain experts can provide a deeper dive.`);
    } else if (routeTenant) {
      try {
        const tenant = this.tenantConfigManager.getTenant(routeTenant);
        if (!tenant) {
          logger.warn('Routing tenant not found', { meta: this.meta });
        } else {
          const displayName = tenant.channel_name || routeTenant;
          const channelLink = tenant.channel_link ? `[${displayName}](${tenant.channel_link})` : `${displayName}`;
          footerParts.push(`💬 Not resolved? Please re-post in the 👉 ${channelLink} channel where our domain experts can provide a deeper dive.`);
        }
      } catch {
        logger.error('Failed to get routing tenant info', { meta: this.meta });
      }
    }

    // Show TypeSpec skill promo when the effective tenant is the TypeSpec channel (or the default channel for backward compatibility)
    const effectiveTenant = routeTenant ?? currentChannelTenant;
    if (effectiveTenant === KnownTenants.TypeSpec || effectiveTenant === KnownTenants.Default) {
      footerParts.push(`🚀 **Try the Azure TypeSpec Author skill** to write API specifications in TypeSpec! Check out the Quick Start and samples [here](https://azure.github.io/typespec-azure/docs/getstarted/typespec-authoring-skill/).`);
    }

    if (footerParts.length === 0) {
      return answer;
    }

    return `${answer}\n\n---\n\n${footerParts.join('\n\n')}`;
  }

  private addReferencesToReply(ragReply: CompletionResponsePayload): string {
    let reply = ragReply.answer;
    if (ragReply.references === null || ragReply.references === undefined || ragReply.references.length === 0) return reply;

    // remove duplicate references
    const referencesMap = new Map<string, Map<string, string>>();
    ragReply.references?.forEach((ref) => {
      const normalizedSource = (ref.source || '').trim();
      const map = referencesMap.get(normalizedSource) ?? new Map<string, string>();
      let url = undefined;
      try {
        url = new URL(ref.link);
      } catch (e) {
        logger.warn('Invalid URL in reference', { meta: this.meta });
        return;
      }
      map.set(url.href, ref.title);
      referencesMap.set(normalizedSource, map);
    });

    const prettierSource = (source: string) => {
      return source
        .split('_')
        .map((word) => word.charAt(0).toUpperCase() + word.slice(1))
        .join(' ');
    };
    const sanitizeReferenceLabel = (label: string) => {
      let cleaned = label.replace(/\r?\n+/g, ' ').trim();
      let previous = '';
      while (cleaned !== previous) {
        previous = cleaned;
        cleaned = cleaned.replace(/\[([^\[\]]+)\]\([^)\n]*\)/g, '$1');
      }
      return cleaned.replace(/(?<!\\)([\[\]])/g, '\\$1');
    };
    reply += '\n\n<br>\n\n**References**\n';
    referencesMap.forEach((links, source) => {
      const sourceName = source ? prettierSource(source) : '';
      links.forEach((title, link) => {
        const rawLabel = sourceName ? `${title} | ${sourceName}` : title;
        const referenceLabel = sanitizeReferenceLabel(rawLabel);
        reply += `- [${referenceLabel}](${link})\n`;
      });
    });
    return reply;
  }

  private async sendContactCard() {
    const card = createContactCard();
    const replyCard = new MessageActivityInput().addCard('adaptive', card as any);
    await sendActivityWithRetry(this.context, replyCard);
  }
}
